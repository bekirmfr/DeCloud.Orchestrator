"""Runs a command at a terminal and types the lines given on stdin, each after a question, as a
person does:  typing.py <command>"""
import os, pty, sys

lines = sys.stdin.read().splitlines()
pid, terminal = pty.fork()
if pid == 0:
    os.execvp("bash", ["bash", "-c", sys.argv[1]])
said = b""
while True:
    try:
        new = os.read(terminal, 4096)
    except OSError:   # the command has ended
        break
    if not new:
        break
    sys.stdout.buffer.write(new)
    said += new
    if said.endswith((b": ", b"go on: ", b"\x1b[20G")) and lines:
        os.write(terminal, lines.pop(0).encode() + b"\n")
        said = b""
sys.stdout.flush()
sys.exit(os.WEXITSTATUS(os.waitpid(pid, 0)[1]))
