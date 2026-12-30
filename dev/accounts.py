"""Stands in for Google and GitHub in the test stack (TEST ONLY).

A test plays the visitor who agrees on the provider's page, so it writes the code
itself: base64url of {"challenge": ..., "user": {...}, "emails": [...]}. Nothing is
stored: the access token is the code again. Like the real ones, it wants the secret
and the PKCE verifier that belongs to the challenge.
"""
import base64
import hashlib
import json
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs


def decode(code):
    return json.loads(base64.urlsafe_b64decode(code + "=" * (-len(code) % 4)))


class Handler(BaseHTTPRequestHandler):
    def answer(self, status, body):
        data = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_POST(self):
        form = parse_qs(self.rfile.read(int(self.headers["Content-Length"])).decode())
        code, verifier = form["code"][0], form["code_verifier"][0]
        challenge = base64.urlsafe_b64encode(hashlib.sha256(verifier.encode()).digest()).rstrip(b"=").decode()
        if form["client_secret"] != ["test-secret"] or decode(code)["challenge"] != challenge:
            return self.answer(400, {"error": "invalid_grant"})
        self.answer(200, {"access_token": code, "token_type": "bearer"})

    def do_GET(self):
        account = decode(self.headers["Authorization"].removeprefix("Bearer "))
        self.answer(200, account["emails"] if self.path == "/user/emails" else account["user"])


ThreadingHTTPServer(("", 8000), Handler).serve_forever()
