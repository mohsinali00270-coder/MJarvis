"""Tests for the voice sidecar with fake engines (the real ones are optional and heavy)."""
import io
import json
import os
import sys
import wave

import pytest

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import app as voice  # noqa: E402
from fastapi.testclient import TestClient  # noqa: E402


class FakeSegment:
    def __init__(self, text):
        self.text = text


class FakeInfo:
    language = "en"
    duration = 1.5


class FakeWhisper:
    def __init__(self):
        self.calls = []

    def transcribe(self, path, language=None, vad_filter=True, beam_size=1):
        with open(path, "rb") as f:
            self.calls.append((os.path.splitext(path)[1], f.read(), language))
        return iter([FakeSegment(" Hello"), FakeSegment(" Jarvis.")]), FakeInfo()


class FakePiper:
    def synthesize_wav(self, text, wav):
        wav.setnchannels(1)
        wav.setsampwidth(2)
        wav.setframerate(22050)
        wav.writeframes(b"\x00\x00" * len(text))


class FakeWakeModel:
    def __init__(self):
        self.frames = 0

    def predict(self, frame):
        self.frames += 1
        return {"hey_jarvis": 0.9 if frame.max() > 1000 else 0.01}

    def reset(self):
        pass


@pytest.fixture
def client(monkeypatch):
    engines = voice.Engines()
    whisper = FakeWhisper()
    engines.stt, engines.tts, engines.wake_factory = whisper, FakePiper(), FakeWakeModel
    engines._tried = {"stt", "tts", "wake"}
    monkeypatch.setattr(voice, "engines", engines)
    monkeypatch.setattr(voice, "VOICE_TOKEN", "")
    c = TestClient(voice.app)
    c.whisper = whisper
    return c


def test_health_reports_engines(client):
    assert client.get("/health").json() == {"stt": True, "tts": True, "wake": True, "detail": None}


def test_health_explains_missing_engines(monkeypatch):
    engines = voice.Engines()
    monkeypatch.setattr(voice, "engines", engines)
    monkeypatch.setattr(voice, "PIPER_VOICE", "")
    body = TestClient(voice.app).get("/health").json()
    assert body["tts"] is False
    assert "PIPER_VOICE" in body["detail"]


def test_stt_transcribes_upload_keeping_the_container_type(client):
    r = client.post("/stt", files={"audio": ("speech.webm", b"webm-bytes", "audio/webm")}, data={"language": "en"})
    assert r.status_code == 200
    assert r.json()["text"] == "Hello Jarvis."
    assert client.whisper.calls == [(".webm", b"webm-bytes", "en")]


def test_stt_rejects_empty_and_oversized_audio(client, monkeypatch):
    assert client.post("/stt", files={"audio": ("a.webm", b"", "audio/webm")}).status_code == 400
    monkeypatch.setattr(voice, "MAX_AUDIO_BYTES", 4)
    assert client.post("/stt", files={"audio": ("a.webm", b"12345", "audio/webm")}).status_code == 413


def test_tts_returns_wav(client):
    r = client.post("/tts", json={"text": "Good morning"})
    assert r.status_code == 200
    assert r.headers["content-type"] == "audio/wav"
    with wave.open(io.BytesIO(r.content)) as w:
        assert w.getframerate() == 22050
        assert w.getnframes() == len("Good morning")
    assert client.post("/tts", json={"text": ""}).status_code == 422


def test_token_is_required_when_configured(client, monkeypatch):
    monkeypatch.setattr(voice, "VOICE_TOKEN", "s3cret")
    assert client.get("/health").status_code == 401
    assert client.get("/health", headers={"X-Voice-Token": "s3cret"}).status_code == 200
    with pytest.raises(Exception):
        with client.websocket_connect("/wake") as ws:
            ws.receive_text()


def test_wake_word_stream(client):
    np = pytest.importorskip("numpy")
    with client.websocket_connect("/wake") as ws:
        ws.send_bytes(np.zeros(voice.FRAME_SAMPLES * 3, dtype=np.int16).tobytes())  # silence
        ws.send_bytes((np.ones(voice.FRAME_SAMPLES, dtype=np.int16) * 5000).tobytes())  # "hey jarvis"
        msg = json.loads(ws.receive_text())
        assert msg == {"wake": "hey_jarvis", "score": 0.9}
