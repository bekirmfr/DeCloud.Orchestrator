# DeCloud Project Memory

**Last Updated:** 2026-07-06
**Status:** Phase 1 (Marketplace Foundation) complete — GPU Proxy production-ready — Phase 2 (User Engagement) in progress — Live Migration Phase J complete (blockdev-snapshot-sync, 2026-06-05). Base-image URL durability fix landed (2026-06-06). CentralIngress redesign documented (2026-06-11) — Step 0 surgical route updates pending application; Steps 1–3 designed but deferred. Unified constraint evaluation applied (2026-07-06): FILTER 2/5-capability/8.1 replaced by spec-derived constraints through the one evaluator, in scheduling and compliance. Constraint vocabulary restructure (subsystem regrouping, kvmAvailable removal, preset + persisted-data migration) staged but NOT yet applied — see VOCABULARY_RESTRUCTURE.md. Node-side GPU daemon-liveness fix (incident root cause) still pending — ordered first and alone per design §7.

---

## Purpose & Context

BMA is developing **DeCloud**, a decentralized cloud computing platform providing **censorship-resistant infrastructure** for AI hosting and general compute workloads. Core mission: infrastructure that cannot be shut down by centralized authorities.

### Core Differentiators

1. **Full VMs** (not containers) — libvirt/KVM, not Akash-style containerization
2. **Censorship resistance** — no KYC, wallet auth, no centralized kill switch
3. **CGNAT support** — relay infrastructure enables 60–80% of residential/mobile nodes to participate
4. **Community templates** — permissionless creation drives network effects
5. **Relay economics** — symbiotic: relay nodes earn passive income, CGNAT nodes get connectivity

### Strategic Vision: "The Minecraft of Compute"

Users don't want "decentralized cloud" — they want to **build and share cool things**. The infrastructure is the enabling layer.

- **Simple primitives** (VMs, templates, nodes) → complex creation
- **Composability** → templates reference templates, multi-VM stacks
- **Permissionless creation** → no approval needed to publish templates
- **Emergent complexity** → community creates use cases never anticipated

---

## Technical Architecture

### System Overview

```
User → Orchestrator (coordinator) → Node Agents (VM hosts)
```

**Orchestrator** (srv020184 — 142.234.200.108):
- VM scheduling and lifecycle management
- Node registration and heartbeat monitoring (15s interval, 2min timeout → offline)
- USDC billing on Polygon, bandwidth-aware hybrid pricing
- MongoDB Atlas for persistence
- React/Vite frontend with WalletConnect

**Node Agents** (e.g., srv022010, ARM nodes):
- KVM/libvirt virtualization — full VMs
- Resource discovery (CPU, RAM, GPU, storage, network)
- WireGuard networking (relay and mesh)
- SQLite for local state (port mappings, VM state)

### VM Types

| Type | Purpose | Status |
|---|---|---|
| General VMs | User workloads — AI, web apps, databases | ✅ Production |
| Relay VMs | WireGuard tunnel + NAT for CGNAT nodes | ✅ Production |
| DHT VMs | libp2p coordination over WireGuard mesh | ✅ Production-verified (2026-02-15) |
| Block Store VMs | Distributed content-addressed storage (5% duty) | ✅ Phases A–J complete (2026-06-05) |

### Networking

**Relay system:** CGNAT nodes get connectivity via relay VMs on public-IP nodes. WireGuard tunnel. The relay earns 5% of what the nodes behind it earn (`Payment:RelayShareRatio`), out of their share. A relay serves one node per 10 Mbps of its line, at most 50.

**Smart port allocation:** 3-hop DNAT forwarding for CGNAT (relay → node → VM), direct for public nodes. Port range 40000–65535. SQLite persistence with startup reconciliation.

**CentralIngress:** Caddy reverse proxy handles HTTP/HTTPS/WS/WSS via subdomain routing. Port allocation skips these protocols — only TCP/UDP gets iptables DNAT.

### Compute & Pricing

**Quality tiers:** Guaranteed (1:1), Standard (1.5:1), Balanced (2:1), Burstable (4:1) overcommit ratios. CPU points from the orchestrator's own processor test.

**Bandwidth tiers:** Basic (10 Mbps, 0.8×), Standard (50 Mbps, 1.0×), Performance (200 Mbps, 1.2×), Unmetered (1.5×). Enforced via libvirt QoS on virtio NIC — both x86_64 and ARM.

**Hybrid pricing:** Platform floor rates + operator custom rates. `Math.Max(operator, floor)` enforced server-side. Operators configure via API or `appsettings.json`.

### GPU Proxy (Production-Ready, 2026-03-13)

**Problem:** Nodes without IOMMU (WSL2, consumer PCs) can't do GPU passthrough to VMs.

**Solution:** CUDA virtualization layer — shim libraries in VM intercept all CUDA calls and forward them via TCP RPC to a daemon on the host with the real GPU.

**Architecture:**
- **Runtime API Shim** (`libcudart.so.12`) — intercepts `cudaMalloc`, `cudaLaunchKernel`, etc.
- **Driver API Shim** (`libcuda.so.1`) — intercepts `cuInit`, `cuGetProcAddress`, etc.
- **GPU Proxy Daemon** — host-side process executing real CUDA operations
- **Transport** — TCP with `TCP_NODELAY` + `TCP_QUICKACK` for sub-ms RPC latency
- **35+ protocol commands** covering memory, execution, streams, events, modules, cuBLAS GEMM

**Performance (RTX 4060 Laptop GPU):**
- Ollama inference (llama3.2:1b): 436 tok/s prompt eval, 13–21 tok/s generation
- PyTorch full fine-tuning (GPT-2, batch=4, seq=128): 1,252 tok/s, 409ms/step
- PyTorch LoRA fine-tuning (r=8, 0.65% trainable): 1,038 tok/s, 493ms/step, 1,360MB peak VRAM
- RPC round-trip: <1ms, 100% GPU offload, zero manual configuration

**Confirmed workloads (2026-03-13):**
- Full PyTorch 2.3.1+cu121 inference ✅
- Autograd / backward pass ✅
- AdamW optimizer step ✅ (moment accumulation + weight update kernels)
- LoRA fine-tuning via PEFT ✅ (GPT-2 loss decreasing, VRAM efficient)
- JupyterLab kernel via LD_PRELOAD ✅
- No cuDNN required — GPT-2/transformers use native CUDA attention kernels

**Key engineering decisions:**
- **TCP_QUICKACK** — The single biggest fix. TCP delayed ACK imposed 40ms per RPC (0.07 tok/s). `TCP_QUICKACK` eliminates this. Must be re-armed before every `read()` — Linux resets it per-operation. Achieved 150× speedup (0.07 → 436 tok/s).
- **CUDA 12 lazy loading** — `CUDA_MODULE_LOADING=EAGER` is mandatory for PyTorch; without it, module registration is deferred to `__cudaInitModule` which the proxy doesn't intercept.
- **CUDA graphs pass-through** — Both shims return `cudaErrorNotSupported`/`CUDA_ERROR_NOT_SUPPORTED`, forcing apps to fall back to direct kernel execution. Correct approach vs attempting emulation.
- **Generic design** — No hardcoded app/GPU dependencies. App-specific config (GGML vars for Ollama, CUDA vars for PyTorch) driven by template `DefaultEnvironmentVariables` written to `/etc/decloud/gpu-proxy.env`.
- **cuBLAS stub** — cuBLAS init requires `cuGetExportTable` (private NVIDIA internals, cannot be proxied). Stub init + proxy only `cublasGemmBatchedEx`/`cublasGemmStridedBatchedEx` for GQA attention.

**CUDA 12.1 / PyTorch 2.3.1 Device Properties Offset Map (RTX 4060, SM8.9):**

| Offset | Field | Value |
|---|---|---|
| 0x184 (388) | multiProcessorCount | 24 |
| 0x270 (624) | maxThreadsPerMultiProcessor | 1536 |
| 0x288 (648) | regsPerMultiprocessor | 65536 |
| 0x2c8 (712) | maxBlocksPerMultiProcessor | 1024 |
| 0x2d0 (720) | reservedSharedMemPerBlock | 65536 |

---

## Platform Status (2026-04-05)

### What Is Working in Production

| Feature | Status |
|---|---|
| End-to-end VM creation and lifecycle | ✅ |
| Wallet-based authentication (Ethereum signatures) | ✅ |
| SSH access (wallet-derived + user-registered keys, cert-based) | ✅ |
| HTTPS with automatic certificates (Caddy) | ✅ |
| Relay infrastructure for CGNAT nodes | ✅ |
| CPU benchmarking and compute point tracking | ✅ |
| USDC payments on Polygon | ✅ |
| WebSocket terminal access | ✅ |
| Bandwidth tiers with libvirt QoS (Basic/Standard/Performance/Unmetered) | ✅ |
| Hybrid pricing (platform floor + operator custom rates) | ✅ |
| Centralized VM lifecycle state machine (VmLifecycleManager) | ✅ |
| CentralIngress-aware port allocation (HTTP/WS skipped) | ✅ |
| Smart port allocation (3-hop CGNAT + direct public) | ✅ |
| Per-service VM readiness tracking (Orchestrator side) | ✅ |
| Node marketplace (search, filter, featured, one-click deploy) | ✅ |
| VM template marketplace (6 seed templates, community, paid) | ✅ |
| Node reputation tracking (uptime 30-day rolling, VMs hosted, completions) | ✅ |
| Review system (templates + nodes, eligibility-verified) | ✅ |
| GPU proxy — Ollama, PyTorch inference + training + LoRA | ✅ |
| DHT infrastructure (libp2p over WireGuard mesh) | ✅ |
| Block Store Phase A–C (bitswap, FlatFS, quota, GC) | ✅ |
| ARM architecture support (Raspberry Pi) | ✅ |
| Windows WSL2 auto-start (watchdog + scheduled task installer) | ✅ |
| System VM resilience redesign (P1–P11) — node-authoritative lifecycle | ✅ |
| System VM identity persistence (ObligationStateService, SQLite) | ✅ |
| Unified artifact pipeline (HTTPS + data: URI inline, SHA256-verified) | ✅ |
| SystemVmReconciler — matrix-driven create/delete, 30s cycle | ✅ |
| System VM templates in MongoDB (SystemVmTemplateSeeder, revision-aware) | ✅ |
| ObligationStateController Layer 3 caller-IP binding (review finding 2.1) | ✅ |
| DeCloud.Builds restructure (src/assets/cloud-init layout per role) | ✅ |
| Binary release pipeline (GitHub Actions, binaries/v* tags) | ✅ |
| Lazysync daemon — continuous VM disk replication (Phase D) | ✅ |
| Live migration on node failure — disk reconstruction from chunk map (Phase D) | ✅ |
| Split-brain prevention — zombie VM detection and cleanup (Phase E) | ✅ |
| Self-healing replication mesh — needs-replica, presence-loss, survey (Phase F) | ✅ |
| Application-consistent capture — guest-fsfreeze envelope (Phase G) | ✅ |
| Bounded-freeze capture — drive-backup sync=top, fsck removed (Phase H) | ✅ |
| blockdev-snapshot-sync — correct temporal coherence, Phase J (2026-06-05) | ✅ |
| Unified constraint evaluation — spec-derived constraints (tier/GPU/replication), one evaluator for scheduling + compliance, tier param removed | ✅ |

### What Is Incomplete

| Gap | Notes |
|---|---|
| NodeAgent readiness monitor | `VmReadinessMonitor` background service — spec in `NODE_AGENT_READINESS_CHANGES.md` |
| Frontend readiness UI | Per-service status display under VM details |
| Node operator dashboard | Earnings, uptime, relay stats, profile management — **Priority 2.1, next focus** |
| Trust badges in frontend | 99.9% uptime, 100+ VMs hosted |
| Node rating aggregates | ReviewService backend ready, not wired to UI |
| Review prompts after VM termination | Frontend only |
| More seed templates | Have 6, target 10–15 then community growth to 50+ |
| Crash-recovery for orphaned lazysync overlays | `LibvirtVmManager` startup handler for `lazysync-overlay-*.qcow2` left by Phase J if node crashes between blockdev-add and DeleteSnapshotNodeAsync |
| Migration CLI | `decloud vm migrate` / `decloud vm drain` — stubs exist, not yet implemented |
| System VM boot time optimizations | apt-get (~190s) remains dominant cost; snapd masking applied; pre-baked base image would eliminate apt entirely |
| Collaboration features | Shared VMs, infrastructure templates (Phase 3) |
| Lightweight node support | Non-KVM nodes — design TBD |
| Alpine Linux system VMs | 50 MB base image, 40× smaller |
| Node evaluation staleness | A stored `NodePerformanceEvaluation` records no `SchedulingConfigVersion`. When admin config changes, the new config reaches nodes in ~20 s via heartbeat while every stored verdict silently stays computed against the old one. Fix: version the evaluation and re-evaluate orchestrator-side on config change. Observed: nodes carrying pre-v2 price multipliers after the v1→v2 migration. |
| Re-evaluation on hardware degradation | Nothing re-evaluates a node whose hardware genuinely degrades (thermal throttling, failing disk, noisy VPS neighbours). Deliberate — automatic re-evaluation would make tier eligibility and pricing flap on ~13% benchmark jitter — but the accuracy cost is unaddressed. |
| VmRepository encryption is a false control | Both constructor branches build an identical `SqliteConnection`, the key is discarded, and the config key is misspelt (`Orchestrator:` vs `OrchestratorClient:`). Fixing the key alone would swap a true warning for a false assurance. Implement properly or remove the pretence. Exposure is modest — the password field is already wallet-encrypted browser-side. |
| libvirt default network churn | Investigate whether taps still orphan from virbr0 once the fixed-width `virsh net-info` parse is corrected (2026-08-05). The re-attacher masked a self-inflicted destroy/recreate cycle for an unknown period. |
| CentralIngress surgical route updates (Step 0) | Replaces O(n) `POST /load` rebuild with per-route `@id`-based admin API operations; extends single-host ceiling from ~1,000 toward ~5,000 VMs. Internal refactor, no infrastructure change. Spec in `STEP_0_CHANGES.md`. |

---

## System VM Boot Performance Analysis (2026-03-28)

This section documents measured boot timing, root causes, and specific fixes ready to apply.

### Measured Timing — BlockStore VM (clean deploy)

| Phase | Duration | Notes |
|---|---|---|
| VM boot (QEMU/libvirt) | 71s | Fixed cost |
| cloud-init: artifact download (curl from virbr0 cache) | ~2s | Replaces 34s gz+b64 decode; served from node-local artifact cache |
| cloud-init: apt-get update | ~190s | 44 MB package list fetch — dominant cost |
| cloud-init: package install | ~40s | 11 packages, 1,242 kB, fast once lists fetched |
| cloud-init total | 343s (5m43s) | Confirmed via `cloud-init analyze show` |
| snapd + LXD services (Ubuntu base image) | ~50s | Pre-installed, useless in system VMs |
| blockstore-node startup | 1s | libp2p peer ID in 300ms |
| node reconciler (SystemVmReconciler) | ~30s | 30s cycle; node-authoritative, no orchestrator round-trip |
| **Total DeployedAt → ActiveAt** | **~9 minutes** | gz+b64 decode eliminated (−34s); orchestrator round-trip eliminated (−60s) |

### Root Causes & Fixes (ready to apply)

**1. `apt-get update` fetches 44 MB of package metadata** (~190s saved)
- `cloud-init analyze show`: `config-package_update_upgrade_install: 230.415s`
- Packages themselves install in <1s after lists are fetched
- **Fix:** `package_update: false` + `package_upgrade: false` in all system VM cloud-init YAMLs

**2. snapd + LXD run inside every system VM** (~50s saved)
- `systemd-analyze blame`: `snapd.seeded.service 24.7s`, `snapd.service 11.9s`, `snap.lxd.activate.service 3.5s`
- Ubuntu 22.04 cloud image ships snapd + LXD — completely unused in system VMs
- **Fix:** Mask in `bootcmd` before any service starts:
```yaml
bootcmd:
  - rm -f /etc/machine-id /var/lib/dbus/machine-id
  - systemd-machine-id-setup
  - systemctl mask snapd.service snapd.socket snapd.seeded.service snap.lxd.activate.service 2>/dev/null || true
```

**3. Binary embedded as gz+b64 in cloud-init YAML** ✅ Fixed (2026-05-01)
- cloud-init parses the entire YAML in Python before writing files — multi-MB binary caused 34s decode
- **Fix applied:** Binary distributed via artifact pipeline. NodeAgent pre-fetches binary from
  GitHub Releases into local artifact cache, serves over virbr0 at `192.168.122.1:5100`.
  Cloud-init runs `curl ${ARTIFACT_URL:dht-node}` in `runcmd` — ~2s vs 34s.
  `GoBinaryBuildStartupService` and bundled `gz.b64` files deleted (P11).

**4. `notify-ready.sh` callback never fired** (~45s saved)
- Callback log was empty — orchestrator found readiness via 15s heartbeat + 30s reconciliation polling
- **Fix:** Push immediate reconciliation from `BlockStoreCallbackController.BlockStoreReady()`

**5. Redundant packages removed from relay-vm-cloudinit.yaml:**
- `python3-pip` — never used (relay API uses stdlib only)
- `htop`, `iftop`, `net-tools` — diagnostic tools, install on demand
- `nginx` (full) → `nginx-light` — only basic reverse proxy features used

### Expected Improvement After Fixes

| Fix | Saves | Status |
|---|---|---|
| `package_update: false` + `package_upgrade: false` | ~190s | ✅ Applied in all system VM cloud-init YAMLs |
| Mask snapd/LXD in bootcmd | ~50s | ✅ Applied in all system VM cloud-init YAMLs |
| Push reconciliation from callback | ~45s | ✅ Applied (BlockStoreCallbackController) |
| Binary via artifact cache (not gz+b64) | ~34s | ✅ Applied (P10/P11) |
| Node-side reconciler (no orchestrator round-trip) | ~60s | ✅ Applied (P6) |
| **Total** | **~379s (~6.3 min)** | ✅ All applied |

**Actual: ~11 min → ~4.7 min** (all fixes applied).
**Pre-baked base image** (no apt at all) → ~2.5 min (not yet done).

### Pre-Baked System VM Base Image (Future Work)

All three system VMs install identical packages: `qemu-guest-agent curl jq openssl python3 wireguard wireguard-tools nginx-light`. A single pre-baked qcow2 with these packages removes apt from the boot path entirely. Build via `virt-customize` as part of `install.sh` or `GoBinaryBuildStartupService`.

### Why debian-12-genericcloud Was Rejected (2026-03-28)

Attempted migration to `debian-12-genericcloud` (~334 MB vs ~427 MB) failed. That image uses `linux-image-cloud-amd64` — a stripped kernel where AHCI/SATA drivers are loadable modules. `cloud-init-local` runs before `udev` finishes loading SATA modules, so `blkid -tLABEL=cidata` returns nothing — the cidata ISO doesn't exist yet when the scan fires. Injecting `datasource_list: [NoCloud, None]` into the base image got cloud-init to run but failed for the same reason — NoCloud probe calls `blkid` internally. The correct fix (`InjectCloudInitSeedAsync` — writing user-data into the overlay before VM start without needing block device scan) requires a guestmount step in `LibvirtVmManager`.

`debian-12-generic` uses `linux-image-amd64` with AHCI compiled in — `/dev/sda` is present before `cloud-init-local` starts. Reverted to this image.

Alpine is immune: `virtio-blk` and `ahci` compiled in by default, and `tiny-cloud` checks `/var/lib/cloud/seed/nocloud/` before any block device scan.

**Defensive fix added to `CloudInitCleaner`:** Now injects `datasource_list: [NoCloud, None]` into every base image during cleaning, preventing future Debian point releases from silently breaking this:
```csharp
"rm -f /etc/cloud/cloud-init.disabled",
"mkdir -p /etc/cloud/cloud.cfg.d && echo 'datasource_list: [NoCloud, None]' > /etc/cloud/cloud.cfg.d/99_datasource.cfg",
```

### Base-image URL durability (2026-06-06)

VM creation `86350f5b-0a87-4534-80a3-45b36f33d51e` failed with HTTP 404 fetching `https://cloud-images.ubuntu.com/releases/jammy/release-20260515/jammy-server-cloudimg-amd64.img`. The dated directory had been pruned by Ubuntu's mirror ~22 days after publication. The orchestrator's seed had been pinning dated URLs under the (incorrect) belief that this was a stable form of pinning.

**Two compounding defects in the seed:**

1. **Directory not durable.** Ubuntu keeps the rolling alias `releases/{codename}/release/` available; the dated `releases/{codename}/release-YYYYMMDD/` siblings are pruned within weeks of each new point release. The previous BASE_IMAGE_DESIGN.md §4.2 wording said upstream prunes "years out, not weeks" — that was wrong for `cloud-images.ubuntu.com`.
2. **Filename pattern mismatch.** Even before pruning, the seed URL combined a release-style directory path with a daily-builds-style filename (`jammy-server-cloudimg-amd64.img`). Released-build directories use `ubuntu-22.04-server-cloudimg-amd64.img`. The seed had been structurally broken from day one; new deploys only worked when nodes had the bytes cached from earlier successful downloads.

**Fix applied:**

- `Orchestrator/Persistence/DataStore.cs` Ubuntu URLs switched to the durable release alias with the correct released-build filenames:
  - `ubuntu-22.04`: `releases/jammy/release/ubuntu-22.04-server-cloudimg-{amd64,arm64}.img`
  - `ubuntu-24.04`: `releases/noble/release/ubuntu-24.04-server-cloudimg-{amd64,arm64}.img`
- SHA256 stays empty (permissive bootstrap remains in effect). When upstream rotates the alias content at the next point release, `ImageManager`'s strict-mode verification fires a clear mismatch — the design's intended "URL has drifted" signal, replacing silent 404s.
- BASE_IMAGE_DESIGN.md §4.2 rewritten. The previous "URL pinning discipline / always use versioned dated builds / avoid latest and current" rule is replaced with "align to the upstream mirror's actual durability boundary, which differs per mirror." The §8 startup-guard recommendation that would have warned on `/latest/` and `/current/` URLs is withdrawn — `/release/` (Ubuntu) and `/latest/` (Debian) are now the correct form.
- `Orchestrator/Models/Common.cs` `BaseImageDescriptor.Url` docstring updated to remove the contradicted "avoid latest/current" advice.

**Sibling distros to audit before next clean-node deploy:**

- `debian-12`: seed still uses dated path `cloud.debian.org/.../20260518-2482/...`. Debian's retention is more generous than Ubuntu's but not infinite. Switch to `cloud.debian.org/images/cloud/bookworm/latest/debian-12-generic-{arch}.qcow2` if/when audit shows the dated path is no longer reachable.
- `fedora-40`: Fedora 40 is past its ~13-month support window (released April 2024). URL may already be dead. Audit; either upgrade to a supported Fedora release or remove.
- `alpine-3.19`: point-versioned (`alpine/v3.19/releases/cloud/nocloud_alpine-3.19.1-...`). Alpine's archive policy needs verification; in principle the filename's version makes content immutable, but the directory's retention is a separate question.

**Why the original guidance was wrong (general lesson):**

"Pinning" was conflated with "looking versioned." The actual property that matters is **whether the upstream mirror commits to keeping the URL addressable**. That is mirror-specific:

- Ubuntu: only the rolling `release/` alias is durable; dated siblings are reaped.
- Debian: `latest/` is durable; dated paths persist longer but eventually rotate.
- Fedora: point-versioned filenames in release directories are durable as long as the version is supported (~13 months).
- Alpine: point-versioned filenames in release directories; archive policy per release.

The takeaway: pick the URL pattern the upstream mirror actually maintains. Content immutability is delivered by SHA256, not by URL shape. When the upstream alias rotates, strict-mode SHA256 verification fires loudly — that is the desired signal, not silent 404s.

**Long-term direction:**

The natural boundary for durability is content addressing on DeCloud-controlled storage — mirror base images into the blockstore (same content-addressed primitive the system already uses for overlay chunks and template artifacts). This shifts URL durability from upstream's responsibility onto ours and fully realises the design intent. Tracked as Phase 3 / future work in BASE_IMAGE_DESIGN.md §6.

---

### CentralIngress redesign (designed 2026-06-11, partially scoped for execution)

The current CentralIngress — a single Caddy instance on `srv020184` owning ports 80 and 443, terminating TLS and reverse-proxying plain HTTP to NodeAgent — has two structural problems documented during the design pass:

1. **Scaling ceiling at ~1,000 VMs.** Every VM lifecycle event triggers a full Caddy config rebuild via `POST /load`. At thousands of routes this is multi-megabyte per event, serialized by a `_reloadLock` semaphore. The hot path is O(n) on every VM start/stop.

2. **Tenant workloads cannot own their own TLS.** Because Caddy always terminates on the only public IP, no in-VM proxy (Coolify/Traefik, an app's own nginx, a Kubernetes ingress) can complete ACME challenges or terminate TLS itself. The current Coolify file-provider override is a workaround for one specific PaaS that does not generalize.

Both tensions trace to one root: TLS termination is mandatory and centralized. Resolved by making termination optional and distributable, using SNI (already plaintext on the wire) as the routing primitive. See `INGRESS_DESIGN.md` for the full architecture, trust model, and rejection analysis for alternatives.

**Architecture (recorded for reference):**

- Wildcard `*.vms.stackfi.tech` has one A record per registered public-IP node — DNS membership equals node membership; per-VM DNS writes eliminated entirely.
- Every public-IP node runs a Routing SystemVM (custom Caddy with the `caddy-l4` module) as a fourth canonical role alongside relay/DHT/blockstore. Same `SystemVmReconciler` pattern, no new deployment machinery.
- Routing SystemVMs do L4 SNI routing only — no certs, no DNS authority, no platform secrets ever land on community-hosted hosts. Capability bounded by what `caddy-l4` *can* do, not by trust in operators.
- Platform terminator tier (the orchestrator host initially, scale-out deferred) holds the wildcard cert and terminates managed-mode TLS.
- Per-VM `IngressMode` toggle (`Managed` default, `Passthrough` opt-in): passthrough VMs receive raw TLS, own their own cert via DNS-01, skip the terminator entirely. Coolify-style redirect loops disappear in passthrough because the VM-side proxy genuinely sees HTTPS.
- Custom Caddy binary distributed via the existing `binaries/v*` release pipeline — same artifact serves the orchestrator host (Step 1) and Routing SystemVMs (Step 3a), built once with reproducible builds and cosign-signed manifest.

**Migration sequence (`INGRESS_DESIGN.md` §8):**

| Step | Goal | Status |
|---|---|---|
| 0 — Surgical route updates | Replace `POST /load` full rebuild with per-route admin API operations; extend single-host ceiling ~5×; internal refactor, no infrastructure change | Pending application — spec in `STEP_0_CHANGES.md` |
| 1 — Custom Caddy build | `caddy-l4` baked into binary; ship to orchestrator host as drop-in replacement; behavior identical (module loaded, unconfigured) | Designed, deferred — spec in `STEP_1_CHANGES.md` |
| 2 — Passthrough mode pilot | NodeAgent raw-TCP tunnel + `IngressMode` toggle + L4 listener; pilot with Coolify users | Deferred |
| 3a–d — Distributed routing | Routing SystemVM as 4th canonical role; wildcard multi-A DNS; per-VM routes pushed to all routing nodes; bandwidth-weighted DNS | Deferred |

**Current stopping point (2026-06-11):** Step 0 is the only step queued. Steps 1–3 are designed and documented but deliberately not in flight. The triggers that would justify pulling them forward are concrete signals from production, not roadmap timing:

- Step 2 becomes urgent if tenant demand for self-managed TLS surfaces (security-conscious enterprises, regulated workloads, anyone running their own ingress controller) — the Coolify override stops being a workaround and becomes a sales liability.
- Step 3 becomes urgent if single-host VM count climbs past ~3,000 in steady state and CPU/NIC pressure on the orchestrator becomes visible in metrics.

Neither pressure exists today. Step 0 alone addresses the operational pain point with the smallest possible change, takes the single-host ceiling well past current scale, and remains correct even if Steps 1–3 never execute.

**Why the design is recorded even though most steps are deferred:** The architectural reasoning, trust-model analysis, and rejection of alternatives — per-node cert delegation with platform-controlled revocation (rejected because browser OCSP soft-fail makes revocation structurally weak), Caddy-on-every-node terminating locally (rejected because nodes lack public IPs, DNS authority, and ACME challenge capability), L7 front-end load balancer (rejected because it recreates the single point of failure) — are non-obvious and do not survive in the codebase. Future contributors looking at `CentralIngressService` need to find this memory before re-litigating settled questions.

**Operational cost of the deferral:** Minimal. The `caddy-l4` commit pin in `caddy/build.sh` would go stale if Steps 1+ sit unbuilt for months; mitigation is to bump the pin and rebuild quarterly as part of normal `binaries/v*` cadence, keeping Step 1 perpetually one half-day of revalidation away rather than letting it bit-rot.

**Documents:** `INGRESS_DESIGN.md` (architecture, trust model, migration sequence), `STEP_0_CHANGES.md` (concrete patches for Step 0), `STEP_1_CHANGES.md` (concrete patches for Step 1, when triggered).

---

## Strategic Roadmap

### Phase 1: Marketplace Foundation — ✅ COMPLETE

| Feature | Date |
|---|---|
| Node marketplace (search, filter, featured, one-click deploy) | 2026-01-30 |
| VM template marketplace (6 templates, community, paid, reviews) | 2026-02-09 |
| Reputation system (uptime tracking + review backend) | 2026-02-09 |
| Bandwidth tier system with libvirt QoS | 2026-02-02 |
| Hybrid pricing model (floor + operator custom) | 2026-02-03 |
| Smart port allocation (3-hop CGNAT + direct) | 2026-02-08 |
| Centralized VM lifecycle management (VmLifecycleManager) | 2026-02-09 |
| CentralIngress-aware port allocation | 2026-02-09 |
| Per-service VM readiness tracking (Orchestrator) | 2026-02-10 |
| DHT infrastructure (libp2p over WireGuard mesh) | 2026-02-15 |
| Block Store Phase A–C | 2026-03-20 |
| GPU proxy (Ollama + PyTorch confirmed) | 2026-03-13 |
| Windows WSL2 auto-start | 2026-04-05 |
| Lazysync + live migration (Phase D) | 2026-04-20 |
| Split-brain prevention (Phase E) | 2026-04-20 |
| Self-healing replication mesh (Phase F) | 2026-05-31 |
| Application-consistent capture — guest-fsfreeze (Phase G) | 2026-06-03 |
| Bounded-freeze capture + reconstruction hardening (Phase H) | 2026-06-03 |
| blockdev-snapshot-sync — correct temporal coherence (Phase J) | 2026-06-05 |
| Unified constraint evaluation (spec-derived constraints, one evaluator) | 2026-07-06 |

---

### Phase 2: User Engagement & Retention — 🔄 IN PROGRESS

#### Priority 2.1: Node Operator Dashboard ⭐⭐⭐⭐ — **Next Focus**
- **Impact:** HIGH — attracts and retains node operators
- **Effort:** MEDIUM (3 weeks)
- Earnings (lifetime + pending payout), VMs hosted, uptime (30-day), relay earnings breakdown, profile management

#### Priority 2.2: NodeAgent Readiness Monitor ⭐⭐⭐
- **Impact:** HIGH — completes per-service readiness feature end-to-end
- **Effort:** LOW (1 week) — spec already written (`NODE_AGENT_READINESS_CHANGES.md`)
- `VmReadinessMonitor` background service + heartbeat reporting

#### Priority 2.3: Frontend Readiness UI ⭐⭐⭐
- Per-service status display under VM details (companion to 2.2)
- **Effort:** LOW (2–3 days after 2.2 ships)

#### Priority 2.4: Reputation Frontend Polish ⭐⭐
- Trust badges (99.9% uptime, 100+ VMs hosted)
- Node rating aggregates in marketplace
- Review prompts after VM termination
- **Effort:** LOW (1 week)

#### Priority 2.5: Template Library Growth ⭐⭐
- Target: 10–15 seed templates, then community growth to 50+
- Candidates: Nextcloud, Whisper AI, Ollama chatbot, Minecraft server, Jellyfin, VPN/Tor relay, Mastodon

---

### Phase 3: Collaboration & Advanced Features

#### Priority 3.1: Shared VMs (Multi-Wallet Access) ⭐⭐⭐
- Multiple users access same VM — team dev environments
- `authorizedWallets` list on VM model, owner manages collaborators
- **Effort:** MEDIUM (3 weeks)

#### Priority 3.2: Infrastructure Templates (Multi-VM) ⭐⭐
- One-click deployment of interconnected VM stacks
- Example: web + database + Redis + load balancer
- **Effort:** HIGH (5–6 weeks)

#### Priority 3.3: Live Network Visualization ⭐⭐
- Interactive globe/map: nodes, VMs, relay connections, real-time
- Public-facing, marketing value
- **Effort:** HIGH (4 weeks)

---

### Phase 4: Monetization & Premium Features

**Prerequisites:** 50+ active nodes, 3+ months operation, XDE token launched.

#### Priority 4.1: Optional Premium Node Staking ⭐⭐⭐
- XDE staking for premium marketplace placement — strictly **optional**
- Free tier always available; staking is differentiation not gatekeeping
- Must earn reputation first (95%+ uptime, 10+ completions)
- Stake is lockable, not slashable (security deposit model)

#### Priority 4.2: Advanced Analytics Dashboard ⭐⭐
- Historical uptime trends, earnings projections, competitive benchmarking
- **Effort:** MEDIUM (2–3 weeks)

---

## Success Metrics

### Phase 1 — ✅ Complete
- ✅ Node marketplace complete
- ✅ VM template marketplace complete (6 seed templates)
- ✅ Community template workflow live
- 🎯 50+ community templates (ongoing)
- 🎯 75% of new VMs deployed from templates

### Phase 2 — In Progress
- 🎯 Node operator dashboard live
- 🎯 50+ active node operators
- 🎯 200+ reviews submitted
- 🎯 10–15 seed templates

### Phase 3 — Future
- 🎯 20% of VMs shared across wallets
- 🎯 10,000+ total VMs deployed

---

## Key Learnings & Principles

### Architectural Principles

1. **Security first** — wallet-based auth, encrypted communications, minimal attack surface
2. **KISS** — industry-standard solutions over custom implementations
3. **Deterministic state** — `SHA256(machineId + walletAddress)` for stable node IDs
4. **Authoritative source** — Orchestrator maintains truth, nodes report current state
5. **Graceful degradation** — system continues working if components fail
6. **Centralized lifecycle** — all VM state transitions through `VmLifecycleManager`: validate → persist → effects (best-effort, individually guarded)
7. **Absent state is not a negative decision** — missing data means "unknown, wait", never "no". Treating an unfetched value as a decision caused an endless VM-deploy loop (missing `PerformanceEvaluation` read as a number) and a relay tunnel torn down on every restart (missing CGNAT data read as "no relay needed"). Guard on the invariant that exists (`IsFullyInitialized`), and refuse before doing expensive work rather than failing in the middle of it.
8. **One quantity, one implementation** — a formula copied between orchestrator and node will drift. A hand-copied tier-cost expression lost a `(double)` cast and diverged 17–38% from the scheduler that admitted the VM. Shared quantities live in `DeCloud.Shared`, beside the type they operate on; derived values (e.g. `BaselineOvercommitRatio` = Burstable's ratio) are computed, not stored twice.
9. **A repair that fires unconditionally will mask the fault it repairs** — a fixed-width string match on `virsh net-info` never matched, so every agent start destroyed and recreated virbr0, orphaned every tap, then re-attached them. The repair worked so well the damage went unnoticed. Detection must be verified independently of the recovery it triggers.
10. **Instrumentation is load-bearing** — during one investigation an unqualified `uptimeSeconds` in an agent-shaped payload was read as agent uptime when it was the host's, `strings` silently missed UTF-16 .NET literals (use `strings -el`), and journald discarded the only window that mattered. The bug took hours; the untrustworthy tooling took longer. A field whose name does not state its subject is a defect with the same weight as the code it describes — and note the first of these was itself misdiagnosed for most of the session as "reports the wrong value", when the value was always right and only the name was wrong.

### Major Realizations

- **Simplicity wins** — wallet-encrypted passwords beat complex ephemeral SSH keys
- **Focus on unique value** — censorship resistance matters more than distributed storage pooling
- **Reusable infrastructure** — relay system could be a standalone product ("DeCloud Relay SDK")
- **Mobile integration** — hybrid architecture: lightweight tasks for mobile, full VMs for servers
- **Network effects first** — features enabling sharing/discovery grow the platform fastest

### Performance Insights

- **CPU quota critical** — incorrect calculations caused 18-min boot times (vs. 2-min optimal)
- **MAC-pinned netplan blocks migration boot** — overlay carries source node MAC in `/etc/netplan/50-cloud-init.yaml`; bootcmd must overwrite it before networkd starts or `network-online.target` hangs forever
- **systemctl in bootcmd hangs on D-Bus** — `systemctl start qemu-guest-agent` in migration `bootcmd` blocks indefinitely before D-Bus is ready; remove it — the `qemu-guest-agent.service` symlink in `multi-user.target.wants` handles startup automatically
- **drive-backup temporal incoherence** — `drive-backup sync=full/top` reads clusters unfrozen over tens of seconds; coupled ext4 metadata structures captured at different wall-clock moments produce temporal incoherence that `qemu-img check` cannot detect; use blockdev-snapshot instead
- **blockdev-snapshot requires no backing-file in overlay header** — `qemu-img create -f qcow2` must NOT use `-b`; QEMU already holds write lock on disk.qcow2 and cannot open it as backing file via blockdev-add
- **Speed measurements are not repeatable** — a node busy with other programs delivers less; sysbench on one node ranged from 1,560 to 7,600. Since the end of 2026 the orchestrator measures the processor itself (`ProcessorTest`) and sysbench is gone. Node evaluation is pinned at explicit lifecycle moments, not recomputed on every inventory refresh; otherwise capacity, tier eligibility and pricing would flap on measurement noise
- **Log volume is a retention budget** — at Debug the node agent emitted ~7.2 journal entries/s idle, leaving ~2 h of history and destroying the evidence for a rare crash. Dropping transport chatter and logging reconciler decisions on change rather than per cycle cut this ~700×. Keep the reconciliation matrix verbose; silence what repeats unchanged
- **apt-get update dominant** — 190s of 343s cloud-init time is package list fetch; disabling it cuts boot by ~55%
- **TCP_QUICKACK critical for RPC** — 40ms delayed ACK kills GPU proxy throughput; must re-arm before every `read()`
- **Lazy loading breaks module registration** — `CUDA_MODULE_LOADING=EAGER` mandatory for PyTorch

### What NOT to Build (Anti-Priorities)

- ❌ Custom VM image uploads — security risk, complex, low ROI
- ❌ Mandatory staking — contradicts "universal participation" principle
- ~~❌ Live migration~~ → ✅ Implemented (Phase J, 2026-06-05) — node-offline triggers automatic full-disk reconstruction and VM reboot on best available node; blockdev-snapshot-sync guarantees temporal coherence
- ❌ Team workspaces — niche until user base grows
- ~~❌ DHT-based discovery~~ → ✅ Implemented (2026-02-15)

---

## On the Horizon

### Near-Term (Next 3 Months)
- Node operator dashboard (Priority 2.1) — highest impact for operator growth
- NodeAgent readiness monitor + frontend UI (completes Phase 1.4)
- System VM boot optimization (fixes identified — apply `package_update: false`, mask snapd/LXD)
- Template library growth to 10–15 seed templates
- Frontend reputation polish (trust badges, review prompts, node ratings)
- CentralIngress Step 0 — surgical route updates, extends single-host ceiling ~5×; spec in `STEP_0_CHANGES.md`

### Mid-Term (6–12 Months)
- **Mobile integration:** Two-tier architecture
  - Mobile tier: WebAssembly tasks, ML inference, distributed storage
  - Server tier: full VM hosting (existing)
- **Block Store Phases D–J:** ✅ Complete (2026-06-05). Continuous full-disk replication via blockdev-snapshot-sync (Phase J), automatic node-offline migration, disk reconstruction from chunk map, self-healing mesh replication, split-brain prevention. Crash-recovery for orphaned overlay files remaining.
- **Alpine base images:** 50 MB system VMs, 5-second boot, ~6.5-min → ~2-min total deploy time
- **Smart contract coordination:** Move toward true decentralization

### Long-Term Vision
- **DeCloud Relay SDK** — standalone product for other decentralized platforms (Akash, Filecoin, residential validators). Addressable market: $5M–$25M.
- **Geographic expansion** — compliance frameworks for different jurisdictions
- **AI-specific optimizations** — GPU scheduling, model caching, inference templates, pipeline-parallel distributed inference via block store model shards
- **Blockchain migration** — centralized orchestrator → smart contract governance

---

## Approach & Patterns

### Development Workflow
1. Check GitHub/documentation before making changes
2. Understand root causes, not just symptoms
3. Apply evidence-based recommendations
4. Maintain comprehensive documentation
5. Evolutionary changes over revolutionary restructuring

### Technical Patterns
- **Dependency injection** — throughout .NET services
- **Async/await** — proper async patterns everywhere
- **Separation of concerns** — clean service boundaries
- **Defensive programming** — comprehensive error handling, retry mechanisms
- **Feature flags** — gradual rollouts for major changes

### Deployment Methodology
- **Automation** — `install.sh` scripts with backup/rollback
- **systemd hardening** — proper service configuration, security directives
- **Secret management** — environment files, no hardcoded credentials
- **Comprehensive logging** — structured logging for troubleshooting
- **Production-grade always** — even in dev, maintain production standards

---

## Tools & Resources

### Backend Stack
- **.NET 8 / C#** — Orchestrator and Node Agent
- **MongoDB Atlas** — Orchestrator persistence
- **SQLite** — Local node state
- **libvirt/KVM** — Virtualization
- **WireGuard** — Overlay networking
- **Caddy** — Reverse proxy with auto-HTTPS

### Frontend Stack
- **React / TypeScript** — UI
- **Vite** — Build tool
- **WalletConnect / Reown AppKit** — Wallet authentication
- **Nethereum** — Ethereum signature verification

### Infrastructure
- **Ubuntu Linux** — OS for all servers
- **Cloudflare** — DNS management
- **Polygon** — Blockchain for USDC payments
- **Let's Encrypt** — SSL certificates

### Development Tools
- **Visual Studio** — .NET development
- **GitHub Actions** — CI/CD
- **MongoDB Compass** — Database GUI
- **cloud-init analyze** — Boot time diagnosis

---

*For full technical implementation details of each feature, see PROJECT_FEATURES.md.*