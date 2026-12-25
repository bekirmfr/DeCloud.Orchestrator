"""Runs on a lab node: read every block named on stdin from the node's own
BlockStore, at argv[1], and check it. The store answers only its node, so this
uses the node's own key for it.

A block's name is the SHA-256 of its content: "b", then base32 of the bytes
01 55 12 20 and the hash. So a block with the right hash is the same block.
"""
import base64
import hashlib
import json
import sqlite3
import sys
import urllib.request

node = sqlite3.connect("file:/var/lib/decloud/vms/obligation-state.db?mode=ro", uri=True)
state, = node.execute("SELECT state_json FROM obligation_state WHERE lower(role) = 'blockstore'").fetchone()
key = next(value for name, value in json.loads(state).items() if name.lower() == "authtoken")

blocks = sys.stdin.read().split()
bad = 0
for cid in blocks:
    try:
        request = urllib.request.Request(
            f"http://{sys.argv[1]}:5090/blocks/{cid}", headers={"Authorization": f"Bearer {key}"})
        with urllib.request.urlopen(request, timeout=30) as answer:
            digest = hashlib.sha256(answer.read()).digest()
    except OSError as error:
        print(f"{cid}: {error}", file=sys.stderr)
        bad += 1
        continue
    name = "b" + base64.b32encode(b"\x01\x55\x12\x20" + digest).decode().lower().rstrip("=")
    if name != cid:
        print(f"{cid}: different content", file=sys.stderr)
        bad += 1
print(f"{len(blocks) - bad} of {len(blocks)} blocks are the same")
sys.exit(1 if bad or not blocks else 0)
