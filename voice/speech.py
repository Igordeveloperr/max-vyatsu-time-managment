import json
import subprocess
from http.server import BaseHTTPRequestHandler, HTTPServer
import numpy as np
import onnx_asr
import onnxruntime as ort

ort.disable_telemetry_events()
options = ort.SessionOptions()
options.intra_op_num_threads = 4
options.inter_op_num_threads = 1
options.enable_cpu_mem_arena = False
model = onnx_asr.load_model('gigaam-v3-e2e-ctc', '/app/model', quantization='int8',
                            providers=['CPUExecutionProvider'], sess_options=options)


def recognize(pcm):
    samples = np.frombuffer(pcm, dtype='<i2').astype(np.float32) / 32768
    if not samples.size or np.max(np.abs(samples)) < 0.001:
        return ''
    # Keep quiet consonants at both edges. No noise gate, VAD or silence trimming.
    padded = np.pad(samples, (2400, 3200))
    return model.recognize(padded, sample_rate=16000).strip()


class Speech(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        self.send_error(404) if self.path != '/health' else self.send_response(200)
        if self.path == '/health':
            self.end_headers()

    def do_POST(self):
        if self.path != '/recognize':
            return self.send_error(404)
        try:
            length = int(self.headers.get('Content-Length', 0))
            if not 0 < length <= 8 * 1024 * 1024:
                return self.send_error(413)
            self.connection.settimeout(10)
            audio = self.rfile.read(length)
            pcm = subprocess.run(
                ['ffmpeg', '-loglevel', 'error', '-protocol_whitelist', 'pipe',
                 '-i', 'pipe:0', '-t', '61', '-vn', '-ar', '16000', '-ac', '1',
                 '-c:a', 'pcm_s16le', '-f', 's16le', 'pipe:1'], input=audio, stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL, timeout=12, check=True).stdout
            if len(pcm) > 60 * 32000:
                return self.send_error(413)
            body = json.dumps({'text': recognize(pcm)}).encode()
        except (ValueError, OSError, subprocess.SubprocessError):
            return self.send_error(422)
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)


if __name__ == '__main__':
    HTTPServer(('0.0.0.0', 8090), Speech).serve_forever()
