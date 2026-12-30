"""Runs on a lab node: read every block named on stdin from the node's own
BlockStore, at argv[1], as the node's owner could. Fails if one isn't encrypted
or holds the text argv[2], or something that every Linux disk has. Prints how
many keys the blocks are encrypted with.
"""
import json
import sqlite3
import sys
import urllib.request

MAGIC = bytes.fromhex("4443434f50590001d61b8e73a940f25c")  # CopyCipher.cs

node = sqlite3.connect("file:/var/lib/decloud/vms/obligation-state.db?mode=ro", uri=True)
state, = node.execute("SELECT state_json FROM obligation_state WHERE lower(role) = 'blockstore'").fetchone()
token = next(value for name, value in json.loads(state).items() if name.lower() == "authtoken")

keys = set()
readable = 0
blocks = sys.stdin.read().split()
for cid in blocks:
    request = urllib.request.Request(
        f"http://{sys.argv[1]}:5090/blocks/{cid}", headers={"Authorization": f"Bearer {token}"})
    with urllib.request.urlopen(request, timeout=60) as answer:
        block = answer.read()
    if not block.startswith(MAGIC) or any(text in block for text in (sys.argv[2].encode(), b"root:x:0:0", b"GNU General Public")):
        readable += 1
    keys.add(block[16:32])
print(f"{len(blocks)} blocks, {readable} readable, {len(keys)} keys", file=sys.stderr)
print(len(keys))
sys.exit(1 if readable or not blocks else 0)
