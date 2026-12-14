# jarvis-voice

A local voice service for JARVIS. Everything runs on your machine, so it also works in private mode.

| Engine | Package | What it does |
|---|---|---|
| Speech to text | `faster-whisper` | `POST /stt` (multipart `audio`, optional `language`) → `{"text": "…"}` |
| Text to speech | `piper-tts` + a voice model | `POST /tts` (`{"text": "…"}`) → `audio/wav` |
| Wake word | `openwakeword` + `numpy` | WebSocket `/wake`: send 16 kHz mono 16-bit PCM, receive `{"wake": "hey_jarvis", "score": 0.93}` |

Each engine is optional. `GET /health` reports which ones loaded and why the others did not.

## Run

```bash
cd jarvis-voice
python -m venv .venv && .venv/Scripts/activate        # Linux/macOS: source .venv/bin/activate
pip install -r requirements.txt                       # or only the engines you want
# A Piper voice, e.g. from https://huggingface.co/rhasspy/piper-voices (the .onnx and its .onnx.json)
set PIPER_VOICE=C:\voices\en_GB-alan-medium.onnx      # Linux/macOS: export PIPER_VOICE=...
set VOICE_TOKEN=pick-a-long-random-string
uvicorn app:app --host 127.0.0.1 --port 8765
```

Then in JARVIS (`appsettings.json` or environment variables):

```json
"Jarvis": { "Voice": { "Enabled": true, "BaseUrl": "http://127.0.0.1:8765", "Token": "pick-a-long-random-string" } }
```

## Settings (environment variables)

| Variable | Default | |
|---|---|---|
| `WHISPER_MODEL` | `base` | `tiny`, `base`, `small`, `medium`, `large-v3`, or `*.en` variants. Bigger is more accurate and slower. |
| `WHISPER_DEVICE` / `WHISPER_COMPUTE` | `auto` / `int8` | Use `cuda` / `float16` on an NVIDIA GPU. |
| `PIPER_VOICE` | (none) | Path to the Piper `.onnx` voice. |
| `WAKE_MODELS` | `hey_jarvis` | Comma-separated openWakeWord model names or `.onnx` paths. |
| `WAKE_THRESHOLD` | `0.5` | Raise it if the wake word fires by mistake. |
| `VOICE_TOKEN` | (none) | When set, every request must send it as `X-Voice-Token`. Set it whenever the port is reachable by others. |
| `MAX_AUDIO_MB` | `10` | Upload limit for `/stt`. |

## Tests

```bash
pip install -r requirements-dev.txt numpy
python -m pytest -q tests
```

The tests use fake engines, so they run without the models.
