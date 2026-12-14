FROM python:3.12-slim
# ffmpeg libraries for decoding browser recordings (webm/ogg) come with faster-whisper's PyAV wheels.
WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY app.py .
# Wake-word models are stored inside site-packages, which the runtime user cannot write, so fetch them now.
RUN mkdir -p /cache && chown nobody /cache \
 && python -c "import openwakeword.utils as u; u.download_models()"
ENV VOICE_HOST=0.0.0.0 VOICE_PORT=8765
EXPOSE 8765
USER nobody
CMD ["python", "app.py"]
