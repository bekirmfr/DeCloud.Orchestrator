#!/usr/bin/env python3
"""Trial (2 Jan 2027, not for master): how much host memory does a VM give back with free page
reporting, and what does it cost in speed? vm-memory.py <image file> <name> <times>"""
import base64, collections, json, os, re, statistics, subprocess, sys, time

image, name, times = sys.argv[1], sys.argv[2], int(sys.argv[3])
here = os.path.dirname(os.path.abspath(__file__))
guest = base64.b64encode(open(f"{here}/vm-memory-guest.py", "rb").read()).decode()


def host_mb(pid):
    return int(re.search(r"VmRSS:\s+(\d+)", open(f"/proc/{pid}/status").read())[1]) // 1024


def one(reporting, run):
    tag = f"{name}-{reporting}-{run}"
    subprocess.run(["qemu-img", "create", "-q", "-f", "qcow2", "-F", "qcow2", "-b", os.path.abspath(image), f"{tag}.qcow2", "12G"], check=True)
    open("user-data", "w").write(f"""#cloud-config
write_files:
  - path: /root/guest.py
    encoding: b64
    content: {guest}
runcmd:
  - [sh, -c, "nohup python3 /root/guest.py >/dev/ttyS1 2>&1 &"]
""")
    open("meta-data", "w").write(f"instance-id: {tag}\nlocal-hostname: trial\n")
    subprocess.run(["cloud-localds", f"{tag}.iso", "user-data", "meta-data"], check=True)
    vm = subprocess.Popen(["qemu-system-x86_64", "-machine", "q35,accel=kvm", "-cpu", "host", "-smp", "2", "-m", "2048", "-display", "none",
                           "-drive", f"file={tag}.qcow2,if=virtio", "-drive", f"file={tag}.iso,if=virtio,format=raw,readonly=on",
                           "-device", f"virtio-balloon-pci,free-page-reporting={reporting}", "-nic", "user,model=virtio",
                           "-serial", f"file:{tag}.screen", "-serial", f"file:{tag}.log", "-monitor", "none"])
    seen, got, start = 0, collections.defaultdict(list), time.time()
    try:
        while time.time() - start < 900:
            time.sleep(0.5)
            marks = re.findall(r"^MARK (\S+) ?(\S*)", open(f"{tag}.log", errors="replace").read(), re.M) if os.path.exists(f"{tag}.log") else []
            for what, value in marks[seen:]:
                got[what].append((value, host_mb(vm.pid)))
                print(f"{tag} {time.time() - start:5.0f}s host={host_mb(vm.pid):5} MB  {what} {value}", flush=True)
            seen = len(marks)
            if not seen and time.time() - start > 200:
                break
            if got.get("end"):
                return got
        for end in ("screen", "log"):
            print("\n".join(open(f"{tag}.{end}", errors="replace").read().splitlines()[-40:]))
        sys.exit(f"{tag} did not finish")
    finally:
        vm.kill(); vm.wait()
        for f in (f"{tag}.qcow2", f"{tag}.iso"):
            os.remove(f)


results = {"off": [], "on": []}
for run in range(times):
    for reporting in ("off", "on") if run % 2 == 0 else ("on", "off"):
        results[reporting].append(one(reporting, run))

middle = statistics.median
lines = [f"### {name}: VM with 2 GB, median of {times}", "", "| | without | with |", "|---|---|---|"]
for what, text in (("idle", "host memory, idle after the start (MB)"), ("after-fill", "right after using 1.2 GB (MB)"),
                   ("rested", "one minute later (MB)"), ("files-cached", "after writing a file of 600 MB (MB)"),
                   ("files-deleted", "after deleting it (MB)")):
    lines.append(f"| {text} | " + " | ".join(str(round(middle(r[what][0][1] for r in results[k]))) for k in ("off", "on")) + " |")
for what, text in (("first-fill", "first time taking 1.2 GB (s)"), ("fill-after-rest", "taking 1.2 GB again after a rest (s)"),
                   ("fills-in-a-row", "40 times 300 MB in a row (s)"), ("steady", "work without taking memory (s)"), ("reread", "reading the cached file (s)")):
    lines.append(f"| {text} | " + " | ".join(f"{middle(float(v) for r in results[k] for v, _ in r[what]):.3f}" for k in ("off", "on")) + " |")
first = results["on"][0]
lines += ["", f"kernel {first['kernel'][0][0]}, VM says reporting: without {results['off'][0]['reporting'][0][0]}, with {first['reporting'][0][0]}; "
          f"in the VM needed/free/files (MB): idle {first['idle'][0][0]}, rested {first['rested'][0][0]}, with files {first['files-cached'][0][0]}"]
print("\n".join(lines))
open(os.environ.get("GITHUB_STEP_SUMMARY", "/dev/null"), "a").write("\n".join(lines) + "\n")
