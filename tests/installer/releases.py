"""Serves a folder of test releases the way GitHub does. NEWEST in it names the newest one."""
import http.server, json, os, sys

root = sys.argv[1]

class Releases(http.server.SimpleHTTPRequestHandler):
    def do_GET(self):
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
