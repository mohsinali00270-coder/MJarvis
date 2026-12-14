"""JARVIS voice sidecar: local speech-to-text, text-to-speech and wake word.

Every engine is optional; /health reports which ones loaded. Audio stays on this machine.
  STT  faster-whisper   (pip install faster-whisper)
  TTS  Piper            (pip install piper-tts, and a voice .onnx model)
  Wake openWakeWord     (pip install openwakeword numpy)

Run:  uvicorn app:app --host 127.0.0.1 --port 8765
"""
from __future__ import annotations

import asyncio
import hmac
import io
import json
import logging
import os
import tempfile
import threading
import time
import wave
from typing import Any, Optional

from fastapi import Depends, FastAPI, File, Form, Header, HTTPException, UploadFile, WebSocket, WebSocketDisconnect
from fastapi.concurrency import run_in_threadpool
from fastapi.responses import Response
from pydantic import BaseModel, Field

log = logging.getLogger("jarvis-voice")

WHISPER_MODEL = os.environ.get("WHISPER_MODEL", "base")
WHISPER_DEVICE = os.environ.get("WHISPER_DEVICE", "auto")
WHISPER_COMPUTE = os.environ.get("WHISPER_COMPUTE", "int8")
PIPER_VOICE = os.environ.get("PIPER_VOICE", "")  # path to e.g. en_GB-alan-medium.onnx
WAKE_MODELS = [m.strip() for m in os.environ.get("WAKE_MODELS", "hey_jarvis").split(",") if m.strip()]
WAKE_THRESHOLD = float(os.environ.get("WAKE_THRESHOLD", "0.5"))
VOICE_TOKEN = os.environ.get("VOICE_TOKEN", "")
MAX_AUDIO_BYTES = int(os.environ.get("MAX_AUDIO_MB", "10")) * 1024 * 1024
MAX_TTS_CHARS = 2000
FRAME_SAMPLES = 1280  # 80 ms at 16 kHz, what openWakeWord expects


class Engines:
    """Loads each engine once, on first use, and remembers why one is unavailable."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self.stt: Any = None
        self.tts: Any = None
        self.wake_factory: Any = None
        self.errors: dict[str, str] = {}
        self._tried: set[str] = set()

    def _once(self, name: str, loader) -> None:
        with self._lock:
            if name in self._tried:
                return
            self._tried.add(name)
            try:
                loader()
            except Exception as ex:  # missing package, model or hardware
                self.errors[name] = f"{type(ex).__name__}: {ex}"
                log.warning("%s unavailable: %s", name, self.errors[name])

    def load_stt(self) -> Any:
        def load() -> None:
            from faster_whisper import WhisperModel
            self.stt = WhisperModel(WHISPER_MODEL, device=WHISPER_DEVICE, compute_type=WHISPER_COMPUTE)
        self._once("stt", load)
        return self.stt

    def load_tts(self) -> Any:
        def load() -> None:
            if not PIPER_VOICE or not os.path.exists(PIPER_VOICE):
                raise FileNotFoundError("set PIPER_VOICE to a Piper voice .onnx file")
            from piper import PiperVoice
            self.tts = PiperVoice.load(PIPER_VOICE)
        self._once("tts", load)
        return self.tts

    def load_wake(self) -> Any:
        def load() -> None:
            import numpy  # noqa: F401  (needed for frames)
            import openwakeword
            from openwakeword.model import Model
            try:
                openwakeword.utils.download_models()
            except Exception:  # offline: use what is already there
                pass

            def factory():
                return Model(wakeword_models=WAKE_MODELS, inference_framework="onnx")
            factory()  # fail now, not on the first connection
            self.wake_factory = factory
        self._once("wake", load)
        return self.wake_factory


engines = Engines()
app = FastAPI(title="JARVIS voice", version="1.0")


def check_token(x_voice_token: Optional[str] = Header(default=None)) -> None:
    if VOICE_TOKEN and not hmac.compare_digest(x_voice_token or "", VOICE_TOKEN):
        raise HTTPException(status_code=401, detail="bad token")


@app.get("/health", dependencies=[Depends(check_token)])
async def health() -> dict:
    await run_in_threadpool(engines.load_stt)
    await run_in_threadpool(engines.load_tts)
    await run_in_threadpool(engines.load_wake)
    detail = "; ".join(f"{k}: {v}" for k, v in engines.errors.items()) or None
    return {"stt": engines.stt is not None, "tts": engines.tts is not None, "wake": engines.wake_factory is not None, "detail": detail}


_stt_lock = threading.Lock()


def transcribe(data: bytes, suffix: str, language: Optional[str]) -> dict:
    model = engines.load_stt()
    if model is None:
        raise HTTPException(status_code=503, detail=engines.errors.get("stt", "speech recognition unavailable"))
    # A temporary file lets the decoder (PyAV/ffmpeg) detect the container (webm, ogg, wav, m4a).
    with tempfile.NamedTemporaryFile(suffix=suffix, delete=False) as f:
        f.write(data)
        path = f.name
    try:
        with _stt_lock:
            segments, info = model.transcribe(path, language=language or None, vad_filter=True, beam_size=1)
            text = "".join(s.text for s in segments).strip()
        return {"text": text, "language": getattr(info, "language", None), "duration": getattr(info, "duration", None)}
    finally:
        try:
            os.remove(path)
        except OSError:
            pass


@app.post("/stt", dependencies=[Depends(check_token)])
async def stt(audio: UploadFile = File(...), language: Optional[str] = Form(default=None)) -> dict:
    data = await audio.read(MAX_AUDIO_BYTES + 1)
    if len(data) > MAX_AUDIO_BYTES:
        raise HTTPException(status_code=413, detail="audio too large")
    if not data:
        raise HTTPException(status_code=400, detail="no audio")
    suffix = os.path.splitext(audio.filename or "")[1] or ".webm"
    return await run_in_threadpool(transcribe, data, suffix, language)


class TtsRequest(BaseModel):
    text: str = Field(min_length=1, max_length=MAX_TTS_CHARS)


_tts_lock = threading.Lock()


def synthesize(text: str) -> bytes:
    voice = engines.load_tts()
    if voice is None:
        raise HTTPException(status_code=503, detail=engines.errors.get("tts", "speech output unavailable"))
    buf = io.BytesIO()
    with _tts_lock, wave.open(buf, "wb") as wav:
        if hasattr(voice, "synthesize_wav"):  # piper-tts >= 1.3
            voice.synthesize_wav(text, wav)
        else:  # piper-tts 1.2
            voice.synthesize(text, wav)
    return buf.getvalue()


@app.post("/tts", dependencies=[Depends(check_token)])
async def tts(body: TtsRequest) -> Response:
    return Response(await run_in_threadpool(synthesize, body.text), media_type="audio/wav")


@app.websocket("/wake")
async def wake(ws: WebSocket) -> None:
    """Binary messages: 16 kHz mono 16-bit little-endian PCM. Replies: {"wake": name, "score": s}."""
    if VOICE_TOKEN and not hmac.compare_digest(ws.headers.get("x-voice-token", ""), VOICE_TOKEN):
        await ws.close(code=1008)
        return
    factory = await run_in_threadpool(engines.load_wake)
    if factory is None:
        await ws.close(code=1011)
        return
    import numpy as np

    model = await run_in_threadpool(factory)
    await ws.accept()
    pending = b""
    last_fire = 0.0
    try:
        while True:
            msg = await ws.receive()
            if msg.get("type") == "websocket.disconnect":
                break
            if msg.get("text") == "reset":
                model.reset()
                pending = b""
                continue
            chunk = msg.get("bytes")
            if not chunk:
                continue
            pending += chunk
            while len(pending) >= FRAME_SAMPLES * 2:
                frame = np.frombuffer(pending[: FRAME_SAMPLES * 2], dtype=np.int16)
                pending = pending[FRAME_SAMPLES * 2:]
                scores = await run_in_threadpool(model.predict, frame)
                name, score = max(scores.items(), key=lambda kv: kv[1]) if scores else ("", 0.0)
                now = time.monotonic()
                if score >= WAKE_THRESHOLD and now - last_fire > 2.0:
                    last_fire = now
                    model.reset()
                    await ws.send_text(json.dumps({"wake": name, "score": round(float(score), 3)}))
    except WebSocketDisconnect:
        pass


if __name__ == "__main__":
    import uvicorn

    logging.basicConfig(level=logging.INFO)
    uvicorn.run(app, host=os.environ.get("VOICE_HOST", "127.0.0.1"), port=int(os.environ.get("VOICE_PORT", "8765")))
