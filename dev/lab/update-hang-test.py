"""Experiment: boot a VM like the relay (same image, packages, watchdog, memory),
force Debian's daily update and record, as the node would, when it stops answering.
Usage: update-hang-test.py <memory MB> <disk operations per second, 0 = no limit>"""
import json, socket, subprocess, sys, threading, time, urllib.request

MEM, IOPS = int(sys.argv[1]), int(sys.argv[2])
USER_DATA = r"""#cloud-config
package_update: true
packages: [qemu-guest-agent, curl, jq, openssl, nginx-light, wireguard, wireguard-tools, python3, fail2ban]
write_files:
  - path: /etc/systemd/system.conf.d/watchdog.conf
    content: |
      [Manager]
      RuntimeWatchdogSec=15s
      RebootWatchdogSec=2min
  - path: /usr/local/bin/note.sh
    permissions: '0755'
    content: |
      #!/bin/sh
      # One line every 5 s: free memory, share of time stalled on memory, the update's processes.
      while :; do
        echo "NOTE up=$(cut -d. -f1 /proc/uptime) availableMB=$(awk '/MemAvailable/{print int($2/1024)}' /proc/meminfo) $(grep full /proc/pressure/memory | cut -d' ' -f1,2) top=$(ps -eo rss=,comm= --sort=-rss | head -3 | awk '{printf "%s:%dMB ",$2,$1/1024}') update=$(systemctl is-active apt-daily-upgrade.service)" > /dev/ttyS0
        sleep 5
      done
  - path: /etc/systemd/system/note.service
    content: |
      [Service]
      ExecStart=/usr/local/bin/note.sh
      [Install]
      WantedBy=multi-user.target
  - path: /etc/systemd/system/go.service
    content: |
      [Service]
      ExecStart=/usr/bin/python3 /usr/local/bin/go.py
      [Install]
      WantedBy=multi-user.target
  - path: /usr/local/bin/go.py
    content: |
      # Stands in for the relay's two Python services; /go starts the daily update.
      import http.server, subprocess
      class H(http.server.BaseHTTPRequestHandler):
          def do_GET(self):
              if self.path == "/go": subprocess.Popen(["systemctl", "start", "--no-block", "apt-daily-upgrade.service"])
              if self.path == "/log": out = subprocess.run("journalctl --list-boots --no-pager; systemctl status apt-daily-upgrade --no-pager; dpkg --audit; grep -c ' upgrade ' /var/log/dpkg.log; tail -5 /var/log/unattended-upgrades/unattended-upgrades.log; uname -r; ls /boot; journalctl -k -b --no-pager | grep -ciE 'out of memory'", shell=True, capture_output=True).stdout
              else: out = b"ok"
              self.send_response(200); self.end_headers(); self.wfile.write(out)
      http.server.ThreadingHTTPServer(("", 8080), H).serve_forever()
runcmd:
  # Only this test decides when the update runs. The relay keeps its timers.
  - systemctl stop apt-daily.timer apt-daily-upgrade.timer
  # Run directly: starting apt-daily.service from here waited forever.
  - echo DOWNLOAD-START > /dev/ttyS0
  - |
    timeout 600 /usr/lib/apt/apt.systemd.daily update
    echo "DOWNLOAD-EXIT $? $(ls /var/cache/apt/archives/*.deb | wc -l) packages" > /dev/ttyS0
  - systemctl daemon-reexec
  - systemctl enable --now note.service go.service
  - echo SETUP-DONE > /dev/ttyS0
"""

def log(*a): print(time.strftime("%H:%M:%S"), *a, flush=True)
def sh(*a): subprocess.run(a, check=True)
def get(path, timeout=3):
    try: return urllib.request.urlopen("http://127.0.0.1:18080" + path, timeout=timeout).read().decode()
    except Exception: return None

open("user-data", "w").write(USER_DATA)
sh("cloud-localds", "seed.iso", "user-data")
sh("qemu-img", "create", "-q", "-f", "qcow2", "-b", "base.qcow2", "-F", "qcow2", "disk.qcow2", "10G")
vm = subprocess.Popen(["qemu-system-x86_64", "-enable-kvm", "-cpu", "host", "-smp", "1", "-m", str(MEM),
    "-drive", "file=disk.qcow2,if=virtio,id=d0,cache=none", "-drive", "file=seed.iso,media=cdrom",
    "-netdev", "user,id=n,hostfwd=tcp:127.0.0.1:18080-:8080", "-device", "virtio-net-pci,netdev=n",
    "-device", "i6300esb", "-watchdog-action", "reset", "-display", "none",
    "-serial", "file:console.log", "-qmp", "unix:qmp.sock,server=on,wait=off"])
time.sleep(2)
q = socket.socket(socket.AF_UNIX); q.connect("qmp.sock"); f = q.makefile("rw")
events = []
def listen():
    for line in f:
        m = json.loads(line)
        if "event" in m and m["event"] in ("WATCHDOG", "RESET", "SHUTDOWN"):
            events.append((time.time(), m["event"])); log("#### VM EVENT", m["event"], m.get("data"))
        elif "error" in m: log("QMP error", m)
def qmp(cmd, **a): f.write(json.dumps({"execute": cmd, "arguments": a}) + "\n"); f.flush()
threading.Thread(target=listen, daemon=True).start()
qmp("qmp_capabilities")

end = time.time() + 900
while "SETUP-DONE" not in open("console.log", errors="replace").read():
    if time.time() > end or vm.poll() is not None: log("setup failed"); sys.exit(1)
    time.sleep(5)
log(*[l for l in open("console.log", errors="replace") if "DOWNLOAD-EXIT" in l])
log("VM ready; idle for 60 s"); time.sleep(60)
if IOPS: qmp("block_set_io_throttle", device="d0", bps=0, bps_rd=0, bps_wr=0, iops=IOPS, iops_rd=0, iops_wr=0)
seen = len(open("console.log", errors="replace").read())
log("---- update started:", get("/go")); start = time.time()

outages, down = [], None
idle = 0
while time.time() - start < 2400 and idle < 12:
    ok = get("/")
    now = time.time()
    if ok is None and down is None: down = now; log("no answer")
    if ok and down: outages.append((round(down - start), round(now - down))); log(f"answers again after {now - down:.0f} s"); down = None
    text = open("console.log", errors="replace").read()
    for line in text[seen:].splitlines():
        if line.startswith("NOTE"): log(line)
    last = [l for l in text[seen:].splitlines() if l.startswith("NOTE")]
    seen = len(text)
    if last and "update=inactive" in last[-1] and ok: idle += 1
    elif last: idle = 0
    time.sleep(5)

log("==== RESULT", f"memory={MEM} iops={IOPS or 'unlimited'} minutes={(time.time() - start) / 60:.1f}")
log("outages (start s, length s):", outages, "still down" if down else "")
log("longest outage:", max([o[1] for o in outages] + [round(time.time() - down) if down else 0]), "s")
log("watchdog resets:", sum(e == "WATCHDOG" for _, e in events), "resets seen:", sum(e == "RESET" for _, e in events))
log(get("/log", 60))
vm.kill()
