"""Read every block named on stdin from the BlockStore at argv[1], and check it.

A block's name is the SHA-256 of its content: "b", then base32 of the bytes
01 55 12 20 and the hash. So a block with the right hash is the same block.
"""
import base64
import hashlib
import sys
import urllib.request

blocks = sys.stdin.read().split()
bad = 0
for cid in blocks:
    try:
        url = f"http://{sys.argv[1]}:5090/blocks/{cid}"
        with urllib.request.urlopen(url, timeout=30) as answer:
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
