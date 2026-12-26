import json
import subprocess
from http.server import BaseHTTPRequestHandler, HTTPServer
from vosk import Model, KaldiRecognizer, SetLogLevel

SetLogLevel(-1)
model = Model('vosk-model-small-ru-0.22')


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
                 '-f', 's16le', 'pipe:1'], input=audio, stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL, timeout=12, check=True).stdout
            if len(pcm) > 60 * 32000:
                return self.send_error(413)
            recognizer = KaldiRecognizer(model, 16000)
            parts = []
            for start in range(0, len(pcm), 8000):
                if recognizer.AcceptWaveform(pcm[start:start+8000]):
                    parts.append(json.loads(recognizer.Result())['text'])
            parts.append(json.loads(recognizer.FinalResult())['text'])
            body = json.dumps({'text': ' '.join(parts).strip()}).encode()
        except (ValueError, OSError, subprocess.SubprocessError):
            return self.send_error(422)
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(body)))
        self.end_headers()
        self.wfile.write(body)


HTTPServer(('0.0.0.0', 8090), Speech).serve_forever()
