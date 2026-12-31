"""Serves a folder of test releases the way GitHub does. NEWEST in it names the newest one.
Under /cloudflare it plays the part of Cloudflare's API that 'decloud secrets' uses, with three
tokens: "good...", "cfut_good..." and "reads" (may not change records). Any other may do nothing."""
import http.server, json, os, sys

root = sys.argv[1]

records = set()

class Releases(http.server.SimpleHTTPRequestHandler):
    def cloudflare(self):
        token = self.headers.get("Authorization", "").replace("Bearer ", "", 1)
        path = self.path.replace("/cloudflare", "", 1)
        good = token.startswith(("good", "cfut_good"))
        result = None
        if self.command == "GET" and path == "/records-left":
            result = len(records)
        elif self.command == "GET" and path == "/zones/zone1" and (good or token == "reads"):
            result = {"name": "example.com"}
        elif self.command == "POST" and path == "/zones/zone1/dns_records" and good:
            body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
            assert body["type"] == "TXT" and body["name"].endswith(".example.com")
            records.add("record1")
            result = {"id": "record1"}
        elif self.command == "DELETE" and path == "/zones/zone1/dns_records/record1" and good:
            records.discard("record1")
            result = {"id": "record1"}
        self.send_response(403 if result is None else 200)
        self.end_headers()
        self.wfile.write(json.dumps({"success": result is not None, "result": result}).encode())

    def do_POST(self):
        self.cloudflare()

    def do_DELETE(self):
        self.cloudflare()

    def do_GET(self):
        if self.path.startswith("/cloudflare"):
            return self.cloudflare()
        newest = open(os.path.join(root, "NEWEST")).read().strip()
        if self.path == "/releases/latest":
            self.send_response(302)
            self.send_header("Location", f"/releases/tag/{newest}")
            self.end_headers()
        elif self.path.startswith("/releases/tag/"):
            self.send_response(200)
            self.end_headers()
        elif self.path.startswith("/api"):
            body = json.dumps([{"tag_name": v, "name": f"{v}: title of {v}", "body": "* a change",
                                "draft": False, "prerelease": "-" in v}
                               for v in sorted(os.listdir(os.path.join(root, "releases/download")))
                               if v == newest or v < newest]).encode()
            self.send_response(200)
            self.end_headers()
            self.wfile.write(body)
        else:
            super().do_GET()

    do_HEAD = do_GET

os.chdir(root)
http.server.ThreadingHTTPServer(("", 8000), Releases).serve_forever()
