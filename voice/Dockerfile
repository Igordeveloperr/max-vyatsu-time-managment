FROM python:3.12-slim
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg curl unzip ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && pip install --no-cache-dir vosk==0.3.45 \
    && curl -fsSL --retry 3 https://alphacephei.com/vosk/models/vosk-model-small-ru-0.22.zip -o /tmp/model.zip \
    && unzip -q /tmp/model.zip && rm /tmp/model.zip
COPY speech.py .
USER 65534:65534
CMD ["python","-u","speech.py"]
