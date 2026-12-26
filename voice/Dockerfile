FROM python:3.12-slim
WORKDIR /app
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg curl ca-certificates \
    && rm -rf /var/lib/apt/lists/* \
    && pip install --no-cache-dir "onnx-asr[cpu]==0.13.0"
ARG MODEL_REV=7f6d12bba540bd0b3bb1c198ad18d7e5b0f043c2
RUN mkdir model && cd model && \
    for file in v3_e2e_ctc.int8.onnx v3_e2e_ctc_vocab.txt config.json; do \
      curl -fsSL --retry 3 "https://huggingface.co/istupakov/gigaam-v3-onnx/resolve/$MODEL_REV/$file" -o "$file" || exit 1; \
    done && \
    echo "2e3fcb7a7b66030336fd10c2fcfb033bd1dc7e1bf238fe5cfd83b1d0cfc9d28e  v3_e2e_ctc.int8.onnx" | sha256sum -c -
COPY speech.py .
USER 65534:65534
CMD ["python","-u","speech.py"]
