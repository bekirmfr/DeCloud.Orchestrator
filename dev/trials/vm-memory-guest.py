"""Runs in the VM. Says on its screen what it does, so that the host can look at its own memory at that moment."""
import glob, hashlib, mmap, os, sys, time

MB = 1 << 20
out = open("/dev/ttyS1", "w")  # not the login screen: its start cuts everyone else off
block = os.urandom(MB)


def say(what, value=""):
    out.write(f"\nMARK {what} {value}\n"); out.flush()


def take(mb):
    """Seconds to fill that much fresh memory, which is given back at the end."""
    start = time.perf_counter()
    memory = mmap.mmap(-1, mb * MB)
    for _ in range(mb):
        memory.write(block)
    took = time.perf_counter() - start
    memory.close()
    return took


def guest_used():
    info = {l.split(":")[0]: int(l.split()[1]) // 1024 for l in open("/proc/meminfo")}
    return f"{info['MemTotal'] - info['MemAvailable']}/{info['MemFree']}/{info['Cached']}"  # needed / free / files


def steady():
    start = time.perf_counter()
    for _ in range(1200):
        hashlib.sha256(block).digest()
    return time.perf_counter() - start


os.system("cloud-init status --wait >/dev/null 2>&1 & sleep 1")
bits = [open(f).read().strip() for f in glob.glob("/sys/bus/virtio/drivers/virtio_balloon/virtio*/features")]
say("reporting", ",".join(b[5] for b in bits) or "no-balloon")
say("kernel", os.uname().release)
time.sleep(75)
say("idle", guest_used())
say("first-fill", take(1200))
say("after-fill")
time.sleep(60)
say("rested", guest_used())
for i in range(4):
    say("fill-after-rest", take(1200))
    time.sleep(40)
say("fills-in-a-row", sum(take(300) for _ in range(40)))
say("steady", steady())
with open("/var/tmp/big", "wb") as f:
    for i in range(600):
        f.write(os.urandom(MB))
os.sync()
time.sleep(40)
say("files-cached", guest_used())
start = time.perf_counter()
with open("/var/tmp/big", "rb", buffering=0) as f:
    while f.read(MB):
        pass
say("reread", time.perf_counter() - start)
os.remove("/var/tmp/big")
time.sleep(45)
say("files-deleted", guest_used())
say("end")
