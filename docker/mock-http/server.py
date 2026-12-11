"""Local HTTP stub used by the HTTP action during development and end-to-end verification."""
import json
import threading
import time
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

calls, keys, lock = Counter(), {}, threading.Lock()


class Handler(BaseHTTPRequestHandler):
    """/flaky/<id>/<n> fails n times, /status/<code>, /slow/<seconds>, /redirect, /calls/<path>; the rest echoes."""

    def do_GET(self):
        self.handle_request()

    def do_POST(self):
        self.handle_request()

    def handle_request(self):
        body = self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode()
        parts = self.path.strip("/").split("/")
        if parts[0] == "calls":
            target = "/" + "/".join(parts[1:])
            return self.reply(200, {"count": calls[target], "idempotencyKeys": sorted(keys.get(target, set()))})

        with lock:
            calls[self.path] += 1
            count = calls[self.path]
            if key := self.headers.get("Idempotency-Key"):
                keys.setdefault(self.path, set()).add(key)

        if parts[0] == "flaky" and count <= int(parts[2]):
            return self.reply(503, {"error": "transient", "call": count})
        if parts[0] == "status":
            return self.reply(int(parts[1]), {"status": int(parts[1])})
        if parts[0] == "slow":
            time.sleep(min(float(parts[1]), 30))
        if parts[0] == "redirect":
            return self.reply(302, {}, {"Location": "http://sqlserver:1433/"})

        data = json.loads(body) if body.startswith("{") else body
        self.reply(200, {"method": self.command, "path": self.path, "call": count, "received": data,
                         "testHeader": self.headers.get("X-Test")})

    def reply(self, status, payload, headers=None):
        data = json.dumps(payload).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        for name, value in (headers or {}).items():
            self.send_header(name, value)
        self.end_headers()
        self.wfile.write(data)


ThreadingHTTPServer(("", 8080), Handler).serve_forever()
