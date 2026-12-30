# DeCloud — Compliance Integration Plan

**Status:** Active — build sequencing for the pre-launch compliance framework
**Created:** 2026-06-26
**Updated:** 2026-07-18 — **Phase 6 re-scoped: CSAM hash matching is TARGETED ON CAUSE, not proactive (Decision 18, superseding 9 and 15; D1 moot).** The flow is *report → hold + preserve → targeted hash check → human decision → law enforcement*. Prompted by the decision to incorporate in **Estonia (EU)**, which forced the question onto its merits instead of a US-shaped checklist: DSA Art 8 forbids general-monitoring obligations and Art 7 protects voluntary investigation, so nothing requires proactive scanning — while GDPR needs a lawful basis that indiscriminate per-cycle hashing would struggle to justify when a reactive mechanism exists. Targeted matching is also the **only way to confirm a report about a private disk without a human ever seeing the material**, which is the gap the reactive path had. **§2 is now EU-anchored and unanswered — counsel must confirm the frame before anything is filed.** **Earlier:** ToS gates at every door + the node declaration carries the acceptance (Decision 17), plus three defects found reading the signing path (freshness verdict discarded; declaration unbound to what was recorded; refusals reported as 500). Public `report.html` + `tos.html` shipped — the abuse intake had no page, and the login page's ToS link went nowhere. Documentation audit; two role-case defects; takedown now archives templates. Phase 6 pass 1 built and verified, then partly reverted per Decision 18 (pass 2a); the targeted scan chain rebuilt and verified with the stub (pass 2b, 2026-07-18 — matcher still gated on §2). Phases 1–5 as recorded: ToS built (**text still counsel-gated — operators type 'accept' on a document headed "NOT YET IN EFFECT"**); Enforcement Core; Template Review Gate; Abuse Reporting; DMCA = no new code. The honest external claim remains *"reactive detection + template-publish review"* — which Decision 18 makes **more** accurate, not less. See §7.
**References:** `COMPLIANCE.md`, `PROJECT_FEATURES.md` §10, `MINECRAFT_VISION_ROADMAP.md`

> **Document ownership (settled 2026-07-16).** `COMPLIANCE.md` owns the **legal
> framework** — the pillars, obligations, policy, and philosophy: *what* the
> platform undertakes and *why*. **This plan owns the design of record** —
> decisions, mechanisms, and build state: *how*, and *what has landed*. Both
> documents previously claimed authority, which is how the spec drifted into
> specifying superseded and unsafe mechanisms for three weeks without anyone
> noticing. The spec no longer names endpoints, interfaces, or schemas; where it
> once did, it points here. **Read build state from §7, never from the spec's
> checklist.**
**Scope:** Turns the four-pillar framework in `COMPLIANCE.md` into a dependency-ordered build plan, grounded in the current code in `DeCloud.Orchestrator`, `DeCloud.NodeAgent`, `DeCloud.Shared`, and the `DeCloudEscrow.sol` contract.

This plan supersedes scattered "Planned" notes where they conflict. Where it states a decision, that decision was made deliberately and should not be silently reverted; reopen it explicitly if a new constraint appears.

---

## 1. Locked Decisions (the ledger)

These hold across all phases. They are the result of design discussion, not defaults.

1. **CSAM detection surface = node-level filesystem scanning, not block-store hashing.**
   The Block Store holds raw 1 MB sectors at arbitrary offsets (content-addressed CIDs over `tmp.raw` chunks); whole-file hash matching is impossible there. `PROJECT_FEATURES.md` currently describes block-store ingestion hashing — that is **wrong** and must be corrected to match `COMPLIANCE.md` and the code.

2. **Escrow forfeiture is removed from scope — not deferred.**
   (The escrow contract closed in December 2026; see the note in `COMPLIANCE.md` under Decision 2.)
   `DeCloudEscrow.sol` v3 has no function to move user funds (explicit contract comment: *"There is NO admin function to drain user funds"*), and `withdrawBalance()` has no pause/freeze gate, so a user can always exit. Faking usage to seize funds is a defeatable override and an anti-pattern. Forfeiture would require a contract redeployment via the migration path. **We do not build it.** The ToS may *reserve* a future cost-recovery right only if counsel advises it is worth having.

3. **Enforcement = withhold-service-only.**
   Platform enforcement never touches deposited funds. It refuses to schedule VMs for a blocked wallet, terminates running VMs, and blacklists. The contract's "user funds are sacrosanct" invariant is treated as a regulatory asset, not a limitation.

4. **Two boundaries, one gate.**
   - `User.Status = Suspended` is the authoritative boundary for **internal, platform-originated** suspensions (someone who acted here and was suspended for it). `UserStatus { Active, Suspended, Deleted }` already exists and is already enforced at token refresh.
   - A provenance-bearing **`BlockedWallets`** denylist is the boundary for **proactive / imported** blocks (sanctions lists, law-enforcement lists, cross-platform intel). Keyed by wallet address; each entry carries `source` (sanctions | law_enforcement | cross_platform | internal), `reason`, `reference`, `addedBy`, `addedAt`. Bulk-importable. Removal is **source-scoped** (a sanctions re-import must never clobber an internal takedown, and vice versa). It **never creates a `User` row**.
   - Both compose into a single predicate, **`IsWalletBlockedAsync(wallet)`**, checked server-side at the action chokepoints. One gate function, two stores answering two different questions.
   - **Checksum-normalize on both write and read** (`AddressUtil().ConvertToChecksumAddress`). Imported lists arrive lowercased; a case mismatch is a silent bypass.

5. **Gate is checked server-side at action time, never via the JWT claim.**
   Access tokens live ~60 min and carry a stale `user_status`. Refusal must re-fetch state at each chokepoint, not trust the token.

6. **AI triage is deferred; manual admin review replaces it for launch.**
   Keep the seams clean so AI slots in later without rework: a nullable `AiAssessment` field on `VmTemplate`, and a **deterministic category→priority/SLA map** for abuse triage (the exact shape an AI would later output). No model calls in v1.

7. **Enforcement vocabulary stays distinct from the existing data-locality `Compliance` trigger.**
   `TransitionTrigger.Compliance` + `NonCompliantSince`/`NonComplianceReason` already exist and mean *geographic/locality* compliance (migrate a VM off a node whose locality violates constraints). Do not overload it. Use `Enforcement` / `VmStatus.Suspended` for legal enforcement.

8. **Admin role string is `"Admin"`.**
   `AdminUserInitializer` assigns `"Admin"`. Lowercase `"admin"` silently fails the role check — both `IsInRole` and the `Roles` attribute are exact string comparisons, so a lowercase check never matches a real admin. It fails **closed**, which is why it stays invisible until someone tries the endpoint. This bit twice: eight `IsInRole("admin")` **call** sites across `VmsController`/`VmDirectAccessController` (fixed 2026-07-10; found by the Phase 6 smoke test, having silently denied admins any authority over user VMs), and the `[Authorize(Roles = "admin")]` **attribute** on `SystemController` (fixed 2026-07-16; found by the doc audit — the earlier sweep's grep matched only the call form, which is how it survived). Both forms are `"Admin"` everywhere now. When checking, grep **both**: `grep -rn 'IsInRole("admin")\|Roles = "admin"\|Roles="admin"' src/ --include=*.cs`

9. **~~CSAM replication ordering = scan-before-replicate; gate on the scan *result*.~~ SUPERSEDED by Decision 18 (2026-07-17).** No scan runs in the replication path any more, so there is no result to gate on: replication is not a CSAM control. *(The reasoning below is kept because it explains why a naive "block until proven clean" gate would have been wrong — a lesson that survives the reversal. If a scan ever returns to a hot path, start here.)*
   The scan runs on the frozen snapshot before `PushBlocksAsync`, and replication is gated on its result — the four states (`NotScanned | Clean | Match | Unscannable`) are **not** a clean/not-clean binary:
   - **Match → block + contain.** Never replicate; suspend + preserve + report (§Phase 6).
   - **Not finished this cycle (budget overrun) → defer.** Retry next round; don't publish content the scan hasn't cleared *yet*. Deferral keeps content on the origin and only postpones redundancy — the sole cost is a temporary durability gap if the origin dies mid-window.
   - **Completed non-match → replicate.** `Clean`, `Unscannable`, and type-skipped all proceed to the `RF>0` push. And while no real matcher is wired, the honest `NotScanned` stub-state proceeds too: **replication must never be blocked merely because a matcher isn't in place**, or the stub would halt the whole platform. *Only a positive match blocks.*
   Forward-compatible with future encryption-at-rest, which slots in *after* the scan clears (Cross-Phase Notes).

10. **Single-VM hold is an orthogonal `VirtualMachine.ComplianceHold` flag, not `VmStatus.Suspended`.**
   Holding one VM (as opposed to suspending a whole wallet) sets a dedicated bool, not the `VmStatus.Suspended` enum value. A status value is overwritten by heartbeat/lifecycle state sync — the node continuously reports a VM's live state, so a status-based hold would be clobbered the moment the VM is observed. An orthogonal flag survives every sync. The node persists the **same** flag in `vms.db` (schema **v9**) and gates its VM manager on it, so the hold holds across node restarts and *before the first heartbeat*. `VmStatus.Suspended` (enum value 5, still transition-less) is left unused for this purpose. **This supersedes Phase 6 step 2's "add `VmStatus.Suspended` transitions"** — Phase 6 reuses `ComplianceHold` instead.

11. **The node enforces; the orchestrator owns desired run-state.**
   The node agent enforces holds and reboots *hung Running* VMs, but it never decides whether a *Stopped* VM should run — it does not `virsh start` a stopped domain on its own. Whether a stopped VM should be running is desired-state, owned by the orchestrator. This is the boundary that keeps the node from reviving owner-stopped, admin-held, or crashed VMs, and is why the health watchdog is gated on `Status == Running`. Consequence, recorded deliberately: node-side auto-recovery of genuinely *crashed* tenant VMs is gone; if wanted it belongs in orchestrator reconciliation with an explicit desired/intended run-state (see §7, open follow-up).

12. **Operator-node takedown = scheduling-off → drain → hard cutoff, graceful-evacuate-first by default.**
   Blocking a wallet that *operates* nodes (not just owns VMs) takes those nodes down in three stages. (a) **Immediately:** `IsSchedulingReady = false` + `NodeStatus.Suspended`, and `LoginNodeAsync` gated so the operator cannot re-enable scheduling. The scheduler already rejects such nodes (FILTER 1 on `Status != Online`, FILTER 1.5 on `!IsSchedulingReady`). (b) **Drain:** the node's *replicated* tenant VMs are evacuated to clean nodes through the **existing** offline-DR migration pipeline — its per-cycle retry and `Unrecoverable` terminal state are the "smart retry"; no parallel drain engine. Only confirmed-replica (`Protected`/`Replicating`) VMs are drained; unconfirmed ones finish seeding on the still-alive source first. **Ephemeral (factor 0) VMs are not drainable** — they resolve to `LazysyncStatus.Lost` at cutoff, by the tenant's own no-durability choice, and never gate the drain. (c) **Hard cutoff** (built): once no drainable replicated VMs remain (verified against the *manifest*, not the race-prone `LazysyncStatus`), revoke JWT + deregister — keeping the JWT live *through* the drain, since `DeregisterNodeAsync` deletes the node record and a VM still pointing at that `NodeId` would be stranded. Graceful-evacuate-first is the default; **immediate hard cutoff is an explicit per-takedown admin override** (`POST /api/admin/compliance/cutoff`), built. It collapses the *grace*, not the *ordering*: ephemeral/unconfirmed VMs are lost at t=0 and confirmed ones migrate from their DHT replica, with the node deregistered a cycle or two later — a literal same-instant deregister is impossible since it would strand the recoverable VMs. The override is a deliberate second action, not a flag, so it can't fire by accident.

13. **Settlement to a blocked operator is withheld, not forfeited.**
   On-chain payout flows only through `GetPendingSettlementsAsync` → the settlement loop, keyed on the node (payee) wallet. A blocked payee's batch is skipped, so the orchestrator never signs a USDC transfer to a suspended/sanctioned wallet — covering both pre-block accrued usage and third-party usage hosted during the drain. The `UsageRecord`s **persist unsettled** (not dropped), so legitimately-earned pre-block income settles normally if the wallet is later cleared. The gate is on the payee only (a blocked *tenant* must not stop a legitimate operator being paid). Permanent forfeiture (sanctions) stays an out-of-band legal action, never a settlement-loop decision.

14. **Already-replicated offending content is quarantined by CID (not by VM); preserve-not-purge.**
   **Scope (2026-07-08): deferred to a later pass — not the first Phase 6 build.** The first pass relies on Decision 9 (a live-scan match never replicates), so VM suspension + overlay preservation is the whole containment story and none of the below is needed yet. This decision is the design for the *later* pass handling the retroactive / backlog / bypassed-origin cases (with the reactive abuse path, Phase 4 P0, as the interim control), and it carries **D2** (the sealed evidence store). Kept here; not built now.
   A held VM stops replicating immediately — lazysync excludes held VMs (`!ComplianceHold`), so replication halts the moment the node knows of the hold. But holding doesn't walk back blocks already in the block-store/DHT, and purging them collides with CSAM evidence-preservation (NCMEC/legal hold). So already-replicated offending content is **quarantined** — stop announcing, stop serving, retain under seal — and the right key is the **CID**, not the VM.
   **When can a *replicated* block even be offending?** Scan-before-publish (Decision 9) means a match stops at the origin and never replicates — so in steady state, never. The only cases are the ones the origin scan couldn't have caught: **retroactive** knowledge (the file wasn't in the hash set when it published; the hash list adds it later), the **pre-scanner backlog** (content replicated before the matcher was wired — all `NotScanned`), and a **bypassed/hostile origin** (modified node software that skipped the scan). All three are discovered *externally* to the holder — a central hash-list update, a backfill sweep, an abuse report, an audit — never by the node itself. That is why the trigger is an admin/orchestrator declaration and the unit is **content**: detection learns "*this hash* is bad," and the same content can sit under many owners or outlive its original VM.
   **Mechanism — authenticated CID declaration → signed broadcast → per-node quarantine + denylist.** An **authenticated admin endpoint declares offending CID(s)**; the orchestrator broadcasts them on a GossipSub topic reusing the exact **HMAC-signed, anti-replay** pattern the `vm-deleted` path already proves. Every subscriber node holding a declared CID runs the quarantine procedure, and the CID is added to a **durable denylist** that refuses it on future publish/replicate too (the content-blocklist analog of the wallet denylist — closes the "it re-arrives later" gap). Human-triggered by design, matching the locked no-automated-CSAM-action rule.
   **The per-node action is one move, grounded in the block-store binary.** Instead of `DeleteBlock` (the `vm-deleted` path), the node **moves the block out of the live blockstore `n.bstore` into a sealed store**. Because **bitswap and GC operate only on `n.bstore`**, that single move gives **serve-deny** (bitswap serves only from `n.bstore`) and **GC-exemption** (GC evicts only from `n.bstore`) for free; dropping the CID from the ~10-min `reannouncePass` lets its DHT provider record **expire on the ~24h TTL** (libp2p has no active un-provide). The three "primitives" I earlier feared collapse into one move + stop-reprovide — a preserve-not-purge sibling of a proven path.
   **Keying on CID dissolves the shared-block question.** Because quarantine acts on content, "who else owns this CID" isn't a policy call — every holder of a known-CSAM CID quarantines it, which is exactly right; the delete path's `cidHasOtherOwners` *skip* must **not** be inherited (skipping would leave known-CSAM served for a co-owner). The only real care is at declaration time: declare the CIDs that reconstruct the flagged **file**, not incidental filesystem-structure/zero blocks that dedup with innocent VMs by coincidence — the declarer's job, not a per-node dilemma.
   **Security-first caveat.** An endpoint that can declare arbitrary CIDs offending and trigger mesh-wide quarantine is a powerful lever: it carries the same HMAC signing as `vm-deleted`, a full audit trail (who declared what, when, on what basis), human-in-the-loop, and guards against declaring legitimate content. That rigor is part of the design, not an add-on.
   **Open (D2): only the sealed evidence store** — where quarantined blocks physically live, encryption at rest, access control, retention, and who authorizes eventual deletion. A custody question for counsel (§2252A handling), tied to the Phase 6 sealed-storage prerequisite (§2). Everything else here is settled. *(Also grounded, high confidence: the DHT provider-lookup — 503-on-indeterminate — and XOR-proximity layer the audit loop and scatter rely on; see §3.1.)*

15. **~~CSAM scan scope is decoupled from replication factor — every tenant VM is scanned, `RF=0` included.~~ SUPERSEDED by Decision 18 (2026-07-17).** The premise was that scanning is a safety property and must not ride a storage decision. That is still true — the change is that scanning is no longer *proactive at all*, so there is no fleet to enrol. `RF > 0` returns to the enrolment filter, because lazysync is once again only about replication. **D1 (the `RF=0` change-source) is moot and will not be built** — a bitmap answers "did anything change since the last cycle?", and there are no cycles. *(Reasoning kept below: it is the record of why the old dirty-bitmap bug did not apply, and why option (a) failed. If proactive scanning is ever revisited, this is the starting point — do not re-derive it.)*
   Hooking the scan at the lazysync `ScanChunks→Push` seam scopes it to `ReplicationFactor > 0`; `RF=0` (ephemeral) VMs are skipped by lazysync entirely (Decision 12 already treats them as non-durable), so they would never be scanned — making a safety property a side effect of a durability opt-in a user can simply decline. Invert it: **scan every tenant VM with a writable overlay; replication — and Decision 9's scan-before-replicate gate — is the `RF>0` tail on the same frozen snapshot.** For `RF>0` the scan shares lazysync's snapshot access and gates the push; for `RF=0` the scan is detection-only (no replication to gate) and needs its own lightweight change-source — the qcow2 overlay's allocated clusters, or a scan-only dirty bitmap. Today's full-export CID-diff is too costly to run per ephemeral VM just to scan. **On the bitmap (D1 note):** it was dropped not as dead weight but because replication moved from *overlay-only* (ship the overlay's changed blocks, tracked by the bitmap) to *full merged-image* capture — overlay-only broke base-image coherence during **cross-node reconstruction** (the target node assembling base image + overlay pieces didn't line up), so the fix was to capture a self-contained merged image and diff it by content hash, which left the bitmap purposeless. That failure was a *replication-reconstruction* problem; a scan-only bitmap (or an overlay-allocated-clusters read) never reconstructs anything cross-node — it's just a local "what did the guest write" read-filter — so the bug that killed the bitmap does **not** apply to reusing one for scanning. Settle this before building. **Out of scope for node-FS scanning:** system VMs (vetted platform code, no tenant data), and **containers** (`DeploymentMode.Container` has no qcow2 overlay — a separate surface, covered only reactively for now).
   **D1 settled (2026-07-08): the `RF=0` change-source is a scan-only persistent QEMU dirty bitmap (option b) — recorded now, built with the real matcher.** The grounding overturned the earlier lean toward overlay-allocated-clusters (option a). Option (a)'s premise — "read the overlay's allocation to learn what changed" — does not hold in the Phase J flow as coded: `SyncVmAsync` merges the overlay back into `disk.qcow2` at the end of **every** cycle (step 8), so between cycles there is no overlay to read, and a self-contained `disk.qcow2`'s allocation is cumulative since creation, not "since last cycle." To make (a) work, the RF=0 flow would have to keep a live overlay across the inter-cycle window (defer the merge one cycle, juggle a 2-deep backing chain, extend crash-recovery and the delete path) — i.e. it does not *reuse* state QEMU already keeps; it would have to *create and maintain* that state by restructuring the proven, coherence-critical snapshot machinery. Option (b) is additive and self-contained: `block-dirty-bitmap-add` (persistent) once per enrolled VM, one `query-named-block-nodes` dirty-count read per cycle, and a `block-dirty-bitmap-clear` at the frozen point. count == 0 ⇒ skip the snapshot **and** the guestmount entirely — and the mount (libguestfs appliance boot, seconds per VM) is the actual per-cycle cost the signal exists to avoid on nodes dense with idle ephemeral VMs. Fail-closed for a safety scan means failing toward *more* scanning: a missing/unreadable bitmap is treated as dirty, never as quiet. The bug that killed the old bitmap was a replication-reconstruction failure and does not apply (per the D1 note above). One caveat recorded honestly: the bitmap's semantics across the blockdev-snapshot + block-commit dance (clear right after `CreateSnapshotAsync`; the later commit re-dirties the window's writes so they count next cycle — content-correct, timing-shifted) is reasoned from QEMU 8.2.2 documentation, not yet executed — smoke-test it when the real matcher lands, before relying on count==0 to skip scans.

16. **No ToS re-sign grace period — a version bump invalidates every prior acceptance immediately.**
   `COMPLIANCE.md` promised 30 days before VM creation is blocked after a material bump; the code never had a window (the acceptance cache keys on version **+ hash**, so a bump self-invalidates), and the code is right. Decided 2026-07-16: **no grace period; the document was corrected to the code.** The version is bumped *because something material changed* — often because counsel required it — so a grace window is a period during which the platform knowingly serves users under terms it has already decided are inadequate, and it exists for no other purpose. The right to act (Decision 4/5's whole point) rests on the user having agreed to the terms **in force**; a window is a hole in exactly that. Compliance is also near-frictionless: the gate surfaces at deploy time, the user signs, the deploy proceeds — a bump costs one signature at next use, not a lockout. **Existing VMs keep running**: the gate is on *new* deployment, since pulling a running workload over a paperwork lapse would be a penalty, not a gate. Two consequences accepted deliberately: (a) **non-interactive clients break at the bump** — an API/script deploy gets `TOS_NOT_ACCEPTED` with no modal to click, which is correct (automation has no more right to deploy under superseded terms than a human) but makes a bump an *operational event* to announce; (b) **any byte change is a bump** — the hash is over the document's exact bytes, so a whitespace edit invalidates every acceptance exactly as a new clause does. Treat the ToS text and `Tos:Version` as one deliberate, reviewed change; never an incidental edit. *Do not reintroduce a grace period without a counsel finding that a notice period is legally required — that is the only argument that survives.*

17. **The ToS identity travels inside any wallet-signed attestation that constitutes onboarding — it is not proven separately.**
   Settled 2026-07-16 (maintainer's design; it replaced a worse proposal of mine — a separate `HasAcceptedCurrentAsync` gate on `RegisterNodeAsync` that would have sent the operator to the web app to sign a **second** acceptance, with the **same wallet**, for the **same act**). The node declaration is already a wallet-signed attestation about this node; the ToS acceptance is a wallet-signed attestation by the same wallet at the same moment. **They are the same signature.** So `decloud register` fetches the current terms, prints them in full, requires a typed `accept`, and folds `Terms of Service version:` + `Terms of Service hash:` into the signed message. The orchestrator matches both against `tos.GetCurrent()` — **read out of the signed text, never from a request field**, which the signature does not cover — and calls `RecordAcceptanceAsync`, writing the same record the web flow writes (keyed `wallet:version`). **One wallet, one agreement, two doors into it:** an operator who registers a node has thereby accepted for VM creation and templates too (verified 2026-07-16: a wallet that never touched the web flow reads `accepted: true`).
   Both lines are required: **the version is a label, the hash is the commitment.** Version-only would make the node acceptance weaker than the web one and would silently pass whenever the document is edited without a bump (Decision 16 notes a whitespace edit *is* a bump).
   This is a rule, not a one-off. Any future flow where a wallet signs its way onto the platform names the terms in the message it signs, rather than proving acceptance through a second channel.
   **Corollary — the gate belongs at the same doors as the blocklist.** Both answer *may this wallet do this?*, so they sit adjacent, in the same style, at the same service boundary: VM create, template create + publish, node registration. **Not** node login: `AutoLoginIfNotLoggedOutAsync` runs on every agent start, so gating it would drop the whole fleet out of scheduling on a bump — an outage for a paperwork reason, landing on tenants who are not party to it. Registration is the operator's acceptance point; login is resumption of service already established. Platform-curated templates are exempt (`IsCommunity == false` — admin-authored, the platform's own content), exactly as system VMs are exempt from the VM gate.

18. **CSAM hash matching is TARGETED ON CAUSE, not proactive across the fleet. Supersedes Decisions 9 and 15; moots D1.**
   Settled 2026-07-17, after the decision to incorporate in Estonia (EU) forced the question to be answered on the merits rather than inherited from a US-shaped checklist. **The flow is: report → hold + preserve → targeted hash check → human decision → law enforcement.** An admin invokes a scan of **one** VM when there is cause — a P0 report names it, or a takedown investigation reaches it. Nothing scans on a timer.
   **Why targeted beats proactive here, in order of weight:**
   - **It is the missing piece of the reactive path, not a retreat from it.** A CSAM report about a *private* VM was, until now, unconfirmable: the only way to check was for a DeCloud admin to look at the disk — i.e. a human viewing the material. Hash matching confirms or clears a report **without any person ever seeing the content.** That is the whole reason to have a matcher at all, and it only works on the targeted path.
   - **In the EU, indiscriminate scanning is a legal risk rather than a mitigation.** DSA Art 8 forbids general monitoring obligations, so nothing requires it; Art 7 protects voluntary investigation, so nothing punishes it either. But GDPR needs a lawful basis that survives necessity and proportionality — and hashing every tenant's files every five minutes, when the law does not ask for it and a reactive mechanism exists, is the hard case to argue. Targeted-on-cause is the easy one: specific cause, documented, proportionate. (Note the direction of travel: Parliament rejected indiscriminate *voluntary* scanning of messaging in March 2026 on exactly these grounds, and the Council's CSAR position drops mandatory detection in favour of risk assessment and mitigation.)
   - **It matches what IaaS actually is.** No IaaS provider scans block storage — not AWS, Hetzner, OVH, DigitalOcean. "Reactive detection + template-publish review" is not a weak posture; it is the industry norm *plus* a review gate most do not have. The plan had been holding DeCloud to a standard nobody meets, inherited rather than chosen.
   - **The node burden was real and mis-shaped.** Operators run hardware we do not control. A per-cycle scan puts their machine in contact with the material and **creates knowledge**, and knowledge creates duties — for a volunteer, silently. It also cannot hold the matcher credential (below).
   - **Honest counterweight, recorded so nobody re-discovers it as a gotcha:** reactive detection is *weak* for IaaS. Reports arrive when people SEE things, and nobody sees a private disk. This posture mostly catches what is publicly exposed. That gap is real, accepted deliberately, and is the argument to revisit if the balance changes.
   **The matcher credential lives on the orchestrator — never on a node.** Providers issue keys to vetted organisations precisely so the corpus cannot become an evasion oracle; a key distributed to anonymous operator hardware defeats that, and would be a fair reason to decline our application. Nodes compute hashes; the orchestrator calls the provider. `ICsamScanner`'s "hashes only leave the node" contract is unchanged — only the recipient is.
   **What this makes SMALLER, which is the tell that it is the right shape:** a hold **force-stops the VM**, so a targeted scan reads a *quiescent* `disk.qcow2`. No overlay, no fsfreeze, no snapshot, no merge-back, no dirty bitmap — the entire coherence-critical apparatus existed only to scan a *running* VM. `ICsamScanner` needs **no change**: it already takes a `frozenDiskPath` and owns its own read-only mount (a shape chosen so the stub would never mount — it turns out to be exactly right for a held VM's disk). The command rides the existing `GetPendingCommands` poll; no new channel.
   **Scan state moves to the abuse report, not `lazysync.json`.** This reverses the pass-1 note "no orchestrator-side scan-state field" and for a good reason: under proactive scanning any external field was a coverage claim waiting to be misread; under targeted scanning the result **is evidence for a specific human decision** and belongs with the report it answers.
   **Unchanged and still correct:** the honesty invariants (a matcher-less build reports `NotScanned`, never `Clean`), the libguestfs/never-host-nbd mount discipline, human confirmation before any report or blacklist, and the external claim — *"reactive detection + template-publish review"*, which this posture makes more accurate rather than less.

---

## 2. Counsel / Administrative Items (non-code, pre-launch)

These are explicitly **not** engineering decisions. They block launch but not the build.

- [ ] Retain legal counsel familiar with CFAA, DMCA, and 18 U.S.C. § 2258A / § 2252A.
- [ ] Counsel to advise on **money-transmission / custody classification** (does any fund-control capability trigger MSB / custody obligations?). Drives whether the ToS reserves any future cost-recovery right.
- [ ] Counsel to advise on **OFAC sanctioned-address screening** obligations (the SDN list includes wallet addresses) — feeds the `BlockedWallets` import sources.
- [ ] File DMCA Designated Agent with the US Copyright Office ($6, https://www.copyright.gov/dmca-directory/).
- [ ] Establish NCMEC CyberTipline account and reporting procedure.
- [ ] **A hash-matching provider agreement (Phase 6)** — candidates: PhotoDNA Cloud (Microsoft), CSAI Match (Google), Shield (Project Arachnid / C3P), Image Intercept (IWF). All free-or-near-free once vetted; vetting runs weeks. The `ICsamScanner` seam is provider-agnostic, so **apply to several in parallel** — but see the jurisdiction item below first.
- [ ] **Counsel: confirm the EU/Estonian frame and re-anchor this checklist.** *(Direction chosen 2026-07-17: incorporate in **Estonia (EU)**. Everything below — and all of `COMPLIANCE.md` — was written US-first and inherited, never decided, so much of it now points at the wrong institutions.)* The expected mapping, **for counsel to confirm, not to rely on as written**:
  - NCMEC / §2258A mandatory reporting → **no EU equivalent duty**. Estonian hotline (Vihjeliin) / INHOPE; voluntary NCMEC reports are still accepted; the planned **EU Centre** would eventually take the triage role the EU currently gets from NCMEC.
  - DMCA designated agent → **DSA notice-and-action** + a published point of contact. The $6 Copyright Office filing may still be worth it *if* there are US users (§512 protection against US claims), but it stops being the load-bearing item.
  - OFAC SDN → **EU consolidated sanctions list**. Note USDC is issued by Circle, a US entity, so US nexus does not simply vanish.
  - Money transmission / custody → **MiCA**, where Decision 2's "the contract has no function that can move user funds" becomes a materially stronger argument than it was.
  - **New, with no US analogue:** a **GDPR lawful basis + DPIA** for any scanning of tenant data (Decision 18 is written to make this the easy case rather than the hard one), and **DSA** obligations proper (notice-and-action, statements of reasons, point of contact, transparency).
  - **Direction of travel:** mandatory risk assessments and reporting to the EU Centre are likely to land in the final CSAR framework even though the Council position drops mandatory detection. **Start documenting a risk assessment now** — it costs nothing and is likely to be demanded.
- [ ] Draft + legally review the ToS document (Phase 1 needs the text + hash).
- [ ] Retroactive rubric review of the Private Browser (Ultraviolet) and Shadowsocks seed templates (Phase 3).

---

## 3. Code-Grounded Starting State

Verified against the repos so future readers don't rediscover it.

**Reusable, already built:**
- Wallet signature verification: `UserService.RecoverAddressFromSignature`, `WalletSshKeyService.VerifyWalletSignature` (Nethereum EIP-191), and `AuthController.GetAuthMessage` nonce pattern. → ToS signing reuses this; no new crypto.
- Admin identity: `Admin:WalletAddress` config → `AdminUserInitializer` → role `"Admin"`; `[Authorize(Roles = "Admin")]` on controllers.
- `UserStatus { Active, Suspended, Deleted }` on `User`; refresh path already rejects non-`Active`.
- `NodeStatus { Offline, Online, Maintenance, Draining, Suspended }` — `Suspended` = "Suspended for violations", now actively used by operator-node takedown (Decision 12) and honored by the scheduler (FILTER 1 rejects `Status != Online`; FILTER 1.5 rejects `!IsSchedulingReady`).
- `VmStatus.Suspended` exists (enum value 5) **but has no entry in `VmLifecycleManager.ValidTransitions`** — no legal path in/out, and now intentionally left that way: the single-VM hold uses the orthogonal `VirtualMachine.ComplianceHold` flag instead (Decision 10), which is **built** (see §7).
- `TemplateStatus { Draft, Published, Archived }`; `VmTemplate` has `IsVerified`, `IsCommunity`, `IsFeatured`; `ValidateTemplateAsync` runs as a fast pre-filter inside `PublishTemplateAsync`.
- Escrow: `DeCloudEscrow.sol` v3, `authorizedCallers`, `batchReportUsage`/`settleCycle`, `withdrawBalance` (no pause gate), no drain function.
- Lazysync pipeline (`LazysyncDaemon`): guest-freeze snapshot → `qemu-img convert -O raw` → `tmp.raw` → `ScanChunksAsync` (CID diff → `changedChunks`) → `PushBlocksAsync` (**raw bytes, no encryption**) → `DeleteSnapshotNodeAsync`. The dirty bitmap was dropped when replication moved from overlay-only to full merged-image capture (Decision 15 D1 note); `changedChunks` — the content-hash diff — is the incremental signal. **Full fine-grained flow: §3.1.**
- `CloudInitCleaner` already mounts guest filesystems, preferring `virt-customize` → `guestmount` (`LIBGUESTFS_BACKEND=direct`) → `qemu-nbd` fallback; `libguestfs-tools` is a known dependency; has an NBD concurrency lock.

**Built since this plan was written (2026-06-27 — see §7 for detail):** `TosAcceptance` + `TosService` + `TosController` + VM-create ToS gate (Phase 1); `IWalletBlocklistService.IsWalletBlockedAsync` + `BlockedWallets`/`BlockSource` + `EnforcementActions` audit + `EnforcementService` + `AdminComplianceController` + admin-compliance UI, **with the gate wired at all three chokepoints** — `CreateVmAsync`, `RegisterNodeAsync`, `PublishTemplateAsync` (Phase 2 core, DoD met); the single-VM hold end-to-end — `VirtualMachine.ComplianceHold`, `SetVmComplianceHoldAsync`, `Suspend/ResumeVmAsync`, heartbeat re-enforcement, node-side persisted hold + VM-manager gate + autostart-disable + watchdog skip + migration exclusion + **lazysync exclusion**; the **complete operator-node takedown** — suspend the operator's nodes + login gate, withhold settlement, drain replicated VMs, hard cutoff once drained, and the immediate-cutoff override (Decisions 12–13); and **Phase 3 template review** — `TemplateStatus.PendingReview`/`Rejected` + review fields, the community-review invariant enforced across create/publish/update/deploy, the admin approve/reject/queue endpoints, edit-after-approval re-review, and the admin review UI.

**Genuinely missing (still to build):** the **real matcher** behind the `ICsamScanner` seam. The seam + honest `NullCsamScanner` remain and the **targeted scan chain around them is now built and verified** (Phase 6 pass 2b, 2026-07-18 — admin orders `scan-vm` on a held VM → node scans → result lands on the report, proven end to end with the stub reporting `NotScanned`; see §7). What pass 1 built and 2a reverted — fleet enrollment, the result-gate, the node-initiated `csam-report` — stays gone; D1 is dead, not pending. Only the matcher itself is gated (§2, on the provider agreement + jurisdiction). **Replica quarantine by CID declaration** — an authenticated admin endpoint that declares offending CID(s) → a signed CID-quarantine broadcast (mirroring the `vm-deleted` path) → per-node move-to-sealed + a durable CID denylist (Phase 6, Decision 14 — grounded 2026-07-08; keying on CID dissolves the shared-block question). Open: the sealed evidence store (custody/counsel). Block encryption-at-rest is out of scope here (noted for forward-compat). *(Phase 4 abuse reporting is now built; Phase 5 DMCA is no-code — see §7.)* Minor, non-load-bearing: a dedicated `CutoffNodes` audit type (currently reuses `TerminateVms` with a `mode` tag), and Phase 3 polish (status-badge colors + a pending-count badge in the nav). *(Verified against the repos 2026-07-16; the takedown's template limb, the two role-case defects, the ToS gates at every door, the discarded freshness verdict, the unbound declaration, and the refusals-reported-as-500 are all fixed — see §7.)*

> **The two gates travel together.** As of 2026-07-16 the ToS gate sits at the same
> doors as the blocklist gate — VM create, template create + publish, node
> registration — because both answer *may this wallet do this?* (Decision 17's
> corollary). The exceptions are deliberate and documented in place: node **login**
> is blocklist-gated but not ToS-gated (gating it would drop the fleet on a bump),
> and the settlement loop is blocklist-only (there is no wallet present to prompt).
> When adding a chokepoint, add both — or write down why not.

### 3.1 Replication flow (lazysync, Phase J) — the seam Phase 6 hooks

Grounded in `LazysyncDaemon.cs` / `QmpClient.cs` (the code). *The design doc `MIGRATION_SYSTEM_DESIGN.md` §6.1 lagged this — it still describes the superseded `drive-backup` + dirty-bitmap model; corrected separately. Phase J = `blockdev-snapshot` inside an fsfreeze bracket + full `qemu-img convert` + CID-diff, no bitmap.*

The chart shows the **target** structure (all tenant VMs enroll; `RF>0` is the replication tail — Decision 15) with the **CSAM scan seam** (Decision 9, not built) marked. The Phase J *mechanism* (snapshot → convert → CID-diff → push → merge) is current; the change from today's code is that the `RF>0` gate moves from *enrollment* to *after* the universal snapshot/scan stage.

```mermaid
flowchart TD
  T0["Cycle timer — every 5 min (5 min startup delay)"]
  T0 --> ENR{"Enroll VM? Running AND tenant AND NOT ComplianceHold AND IsFullyReady — ALL tenant VMs (Decision 15)"}
  ENR -->|no| SKIP["Skip: not enrolled"]
  ENR -->|yes| DISK{"disk.qcow2 exists?"}
  DISK -->|no| SKIP
  DISK -->|yes| STATE["Load lazysync.json (Chunks map, Version)"]

  STATE --> OVL["qemu-img create new overlay qcow2 (no backing header) + chown libvirt-qemu + AppArmor grant"]
  OVL --> FREEZE["guest-fsfreeze-freeze (best-effort; else crash-consistent)"]
  FREEZE --> SNAP["blockdev-add + blockdev-snapshot: guest writes redirect to new overlay; disk.qcow2 now FROZEN + coherent"]
  SNAP --> THAW["guest-fsfreeze-thaw"]

  THAW --> SCAN["CSAM SCAN SEAM — universal, Decision 9 (future): mount frozen disk.qcow2 via libguestfs, hash changed media files (file-map change-source)"]
  SCAN --> SR{"scan result?"}
  SR -->|"Match"| STOP2["STOP: suspend + preserve + report + quarantine — NEVER replicate"]
  SR -->|"not finished in budget"| DEFER["Defer this cycle, retry next round (Decision 9)"]
  SR -->|"non-match: Clean / Unscannable / type-skipped / NotScanned (stub)"| RFGATE{"ReplicationFactor above 0?"}
  DEFER --> MERGE

  RFGATE -->|"no — RF=0 ephemeral: scanned, NOT replicated"| MERGE
  RFGATE -->|yes| CONV["qemu-img convert disk.qcow2 to tmp.raw (full merged raw, skip zero regions)"]
  CONV --> DIFF["ScanChunksAsync: read tmp.raw in 1 MB blocks, skip all-zero, CIDv1 per block, diff vs state.Chunks = changedChunks"]
  DIFF --> EMPTY{"changedChunks empty?"}
  EMPTY -->|yes| MERGE
  EMPTY -->|no| PUSH["PushBlocksAsync: POST each changed block to local BlockStore VM :5090 /blocks"]
  PUSH --> UPD["Update state: Chunks[offset]=cid, Version++, TotalBytes, LastSyncAt"]
  UPD --> REG["RegisterManifestAsync to orchestrator: rootCid, version, changed CIDs, RF"]
  REG --> MERGE["DeleteSnapshotNodeAsync: block-commit overlay into disk.qcow2, job-complete, blockdev-del, rm overlay + tmp.raw"]
  MERGE --> SAVE["SaveStateAsync (lazysync.json) + NotifyBlockstore (dashboard, fire-and-forget)"]

  PUSH --> STORE["BlockStore VM: store block (FlatFS, content-addressed)"]
  STORE --> ANN["Announce provider record to DHT + publish CID to GossipSub new-blocks"]
  ANN --> XOR{"Other BlockStore nodes: XOR distance within adaptive threshold (free space)?"}
  XOR -->|"yes — RF-closest nodes"| PULL["Bitswap pull block, store replica"]
  XOR -->|no| IGN["Ignore (DHT provider record = durable fallback)"]

  REG --> RECV["Orchestrator: record currentVersion (nodeId fencing checked)"]
  PULL -.-> AUD["Orchestrator audit loop: DHT FindProviders(cid) per manifest chunk"]
  AUD --> CONF{"All chunks have at least RF providers?"}
  CONF -->|yes| ADV["Advance confirmedVersion (VM Protected)"]
  CONF -->|no| FLAGN["Flag under-replicated (Kademlia republication recovers; no active push)"]
```

**Step reference (grounded).**

- **Enrollment (per ~5-min cycle).** *Target (Decision 15):* every tenant VM that is `Status=Running` + `!ComplianceHold` + `IsFullyReady` enters the daemon **regardless of `RF`** — the snapshot + scan stage is universal, and `RF>0` gates only the replication tail. *Current code* still adds `ReplicationFactor > 0` to the filter, so `RF=0` VMs don't yet enter; moving that gate down is the Decision 15 change. System VMs are always excluded.
- **1 — Coherent snapshot.** Create a fresh overlay qcow2 (no backing header; the backing edge is wired by QEMU), chown `libvirt-qemu`, AppArmor-grant. Inside a `guest-fsfreeze` bracket (best-effort; crash-consistent fallback), `blockdev-add` + `blockdev-snapshot` redirect guest writes to the overlay, freezing `disk.qcow2` at one filesystem-transaction boundary. One QMP round-trip — the VM is not paused for I/O.
- **1.5 — Flatten.** `qemu-img convert --force-share -f qcow2 -O raw -S 65536 disk.qcow2 → tmp.raw` (backing chain dereferenced, zero regions skipped; safe because `disk.qcow2` is now immutable).
- **2–4 — Change detection (`ScanChunksAsync`).** Read `tmp.raw` in 1 MB blocks, skip all-zero, CIDv1 per block, diff against `state.Chunks` → `changedChunks`. *(No dirty bitmap — every cycle re-reads and re-hashes the allocated disk. The bitmap was dropped when replication moved from overlay-only to full merged-image capture, after overlay-only broke base-image coherence on cross-node reconstruction — see the D1 note in Decision 15.)* Empty → skip to merge.
- **5 — Push (`PushBlocksAsync`).** POST each changed block to the local BlockStore VM (`:5090 /blocks`).
- **6 — Update state.** `Chunks[offset]=cid`; `Version++`; `TotalBytes`, `LastSyncAt`.
- **7 — Register manifest.** `RegisterManifestAsync` → orchestrator (`rootCid`, version, changed CIDs, RF). Orchestrator validates `nodeId == vm.NodeId` (fencing), records `currentVersion`; no replication plan returned.
- **8 — Merge + cleanup (`DeleteSnapshotNodeAsync`).** `block-commit` overlay → `disk.qcow2` → `job-complete` → `blockdev-del` → delete overlay + `tmp.raw`. State persisted; dashboard notify is fire-and-forget.
- **Downstream — scatter (autonomous).** BlockStore VM stores each block (FlatFS), announces a DHT provider record, publishes the CID to GossipSub. Other nodes XOR-filter `distance(peerId, cid)` against an adaptive free-space threshold — only the ≈RF-closest bitswap-pull; DHT records are the durable fallback.
- **Downstream — confirmation (orchestrator audit).** `FindProviders(cid)` per manifest chunk; when all chunks have ≥RF providers, `confirmedVersion` advances (VM `Protected`). Under-replicated chunks flagged, not actively pushed.

**Block-store binary API + GC (grounded, `:5090`).** `POST /blocks?cid=&owner=&manifestVersion=` (store), `GET /blocks/{cid}?owner=` (fetch/reconstruct), `POST /blocks/has` (raw presence), `GET /owners/{vmId}` (ownership list), `DELETE /owners/{vmId}` (**purge all a VM's blocks** — used on VM delete), `POST /manifests` (dashboard). GC evicts confirmed-remote blocks first (from a `confirmed/{vmId}.cids` file the orchestrator pushes after each confirm) then LRU. **What is *not* here — and Decision 14 needs:** no per-CID serve-deny, no DHT announce-withdraw, no GC-pin; the only removal is the full purge above. This is why quarantine is unbuilt (Decision 14). *Grounded in the `dht-node` binary (high confidence): DHT provider lookup (`/providers/{cid}` → `FindProvidersAsync`; returns **503 = indeterminate** on an empty routing table or timed-out walk, so a cold DHT can't fake "0 providers" and trigger a reseed), XOR proximity (`/proximity/{cid}` = `SHA256(peerId) XOR SHA256(cid.Hash())`, called by the block-store binary for scatter decisions), and the `new-blocks` + `vm-deleted` GossipSub topics (DHT nodes relay; block-store nodes act — so a network-wide VM-scoped propagation channel already exists). Still unread: nothing major — the block-store binary is now read too.* **Block-store binary (grounded):** FlatFS store + `boxo/bitswap`; four GossipSub topics (`new-blocks`, `vm-deleted`, `presence`, `needs-replica`); LRU GC at 85% (refuses writes at 95%). **Bitswap and GC both operate only on the live blockstore `n.bstore`** — the serve path (`getBlock`) reads from it, GC evicts from it, and `reannouncePass` (~10 min) re-provides it (records expire on a ~24h TTL). The `vm-deleted` path is **HMAC-signed + anti-replay**, and `deleteOwnerBlocks` skips CIDs shared with another VM (`cidHasOtherOwners`). No serve-deny / pin / sealed-store primitive exists — which is exactly why quarantine (Decision 14) is a *move-to-sealed* sibling of this path rather than a new subsystem.

**CSAM seam (per Decisions 9 & 15).** The scan runs on the frozen snapshot right after step 1, for **every** enrolled VM (universal). Gated on the scan **result**: a `Match` blocks + contains; a completed non-match (`Clean` / `Unscannable` / type-skipped / stub-`NotScanned`) proceeds to the `RF>0` push; a scan not finished in budget defers. `RF=0` VMs stop after the scan (nothing to replicate) and don't need the convert/CID-diff — their scan change-source is the **file map**, not `changedChunks`. **Merge-back (step 8) is the deadline:** a slow scan defers (per-file cap → `Unscannable`) rather than holding the frozen disk open. Containers (`DeploymentMode.Container`, no overlay) never appear here — reactive-only.

---

## 4. Phase Sequence (easy → hard, by dependency)

### Phase 1 — Terms of Service
**Status:** ✅ Built (2026-06-27). `TosAcceptance` model + `tos_acceptances` collection; `TosService` (version from config, hash computed from the embedded document, positive cache, fail-closed when the document is absent); `TosController` `GET/POST /api/tos` with EIP-191 signature verification reusing the existing primitive; VM-create gate wired (surfaced as a 4xx creation-gate failure, and template deploy routes through `CreateVmAsync`). **Remaining:** the embedded ToS text + repeat-infringer clause (counsel — **wallets are signing a draft today**). *Re-sign grace window settled 2026-07-16: **none** — a bump invalidates every prior acceptance immediately, which is what the code already did; `COMPLIANCE.md` was corrected to match (Decision 16). Nothing to build.*
**Goal:** Legal basis that makes every later enforcement action defensible; DMCA safe-harbor prerequisite.
**Depends on:** existing wallet-signature primitive (built). Touches the VM-create path.
**Build:**
- `TosAcceptance` model + collection: `{ walletAddress, tosVersion, tosHash, signature, signedAt }`.
- Static ToS document + stored hash. Includes the **repeat-infringer-termination** clause (required for §512). The escrow-forfeiture clause is included **only** as a reserved future right *if counsel approves* — flagged as not technically enforced.
- `GET /api/tos` (current version + hash), `POST /api/tos/accept` (verify signature recovers the wallet, store acceptance).
- Acceptance gate at **every door a wallet can act through**, server-side at action time, never from a token claim: VM create, community-template create **and** publish, and node registration (Decision 17). Not node login — see Decision 17's corollary. Platform templates exempt.
- Version-bump re-sign flow; VM creation blocked **immediately** on a bump until the wallet signs the new version+hash — no grace period (Decision 16). Existing VMs keep running.

**Definition of done:**
- A wallet cannot create a VM, **create or publish a community template, or register a node** without a stored, signature-verified acceptance of the current ToS version+hash. *(Widened 2026-07-16. The original DoD named only VM creation — and the code satisfied it exactly, which is precisely why templates stayed ungated for months while this section read as done. See the lesson in §7.)*
- For a node, the acceptance is **carried in the declaration itself** and recorded from it (Decision 17); an operator never signs twice.
- A material ToS version bump re-prompts; the new hash is stored alongside the prior acceptance.
- Signature verification reuses the existing primitive (no new crypto introduced).

**Pre-code check:** confirm the actual `CreateVmAsync` signature and the exact insertion point for the acceptance gate.

---

### Phase 2 — Enforcement Core (the spine)
**Status:** ✅ Built (2026-06-27), DoD met. `IWalletBlocklistService` (singleton; owns `blocked_wallets` + `enforcement_actions`; `IsWalletBlockedAsync` = `User.Status == Suspended` OR any denylist source, checksum-normalized, source-scoped removal, bulk import); `EnforcementService` scoped facade (suspend/unsuspend wallet + stop its VMs + suspend its nodes + **archive its published community templates** (added 2026-07-16), per-VM suspend/resume, block/unblock/bulk); `BlockedWallet`/`BlockSource`, `EnforcementAction`/`EnforcementActionType`; `AdminComplianceController` (`[Authorize(Roles="Admin")]`, `/api/admin/compliance/*`) + `admin-compliance.js` UI. The gate is now wired at **all three** chokepoints — `CreateVmAsync`, `RegisterNodeAsync`, `PublishTemplateAsync`. **Extended beyond the original DoD** with the complete operator-node takedown (Decisions 12–13): suspend the operator's nodes + gate re-login, withhold settlement to a blocked payee, drain replicated VMs via the migration pipeline, hard cutoff once drained (manifest-guarded), and the immediate-cutoff admin override (`POST /api/admin/compliance/cutoff`). **This area is complete.** *(One limb of the Build list below — "archive templates" — was missing until 2026-07-16: it was named in Build but not in the DoD, so the DoD passed while the limb was absent. See the audit entry in §7.)*
**Goal:** The single gate, the audit trail, and the atomic takedown that Phases 3, 4, and 6 all call into.
**Depends on:** admin auth (built), VM termination (built), template archiving (`Archived` exists). Phase 1 provides the legal basis.
**Build:**
- `BlockedWallets` collection + model (provenance fields per Decision 4), with source-scoped add/remove and bulk import.
- `IsWalletBlockedAsync(wallet)` = `User.Status == Suspended` **OR** wallet on `BlockedWallets`; checksum-normalized.
- Gate calls (server-side, at action time) at: `CreateVmAsync` (covers raw VM + template deploy — see check below), `RegisterNodeAsync`, `PublishTemplateAsync`.
- `EnforcementActions` append-only collection (never updated/deleted): `{ actionId, reportReference, actionType, targetWallet, targetVmId, targetTemplateId, reason, category, actingAdmin, timestamp, notes }`.
- `AdminComplianceController` (`[Authorize(Roles = "Admin")]`): `POST /api/admin/takedown` orchestrating, atomically and in order: terminate VMs → archive templates → set `User.Status = Suspended` (and/or add to `BlockedWallets`) → write `EnforcementActions`. Returns a summary of actions taken.

**Definition of done:**
- A blocked or suspended wallet is refused at all three chokepoints, verified server-side (not via stale JWT claim).
- Takedown is atomic and always writes exactly one `EnforcementActions` record.
- A sanctions re-import does not lift an internal suspension and vice versa (source-scoped removal proven by test).
- Address case mismatch does not bypass the gate (normalization proven by test).

**Pre-code check:** confirm template deployment converges on `CreateVmAsync` (the single-gate claim depends on it); if it bypasses, add the gate at the deploy entry too.

---

### Phase 3 — Template Review Gate (manual approval)
**Status:** ✅ Built (2026-06-27). See §7 for detail.
**Goal:** Block harm at the highest-leverage amplification point — one bad public template can be deployed thousands of times.
**Depends on:** admin auth (built), existing publish flow. Logs to Phase 2's audit trail.
**What shipped (the invariant: a community template reaches `Published` — listed + deployable — only via admin approval):**
- `TemplateStatus` gained `PendingReview` and `Rejected` (appended, not inserted, so existing 0/1/2 serialization is unchanged). `VmTemplate` gained `ReviewedBy`, `ReviewedAt`, `RejectionReason`, and nullable `AiAssessment` (reserved for the deferred AI triage, Decision 6 — null at launch).
- The gate is enforced at the service boundary, not per-caller: `CreateTemplateAsync` forces a community template off `Published`; `PublishTemplateAsync` routes a community template to `PendingReview` (platform templates publish directly); `UpdateTemplateAsync` clamps a non-admin off `Published`/`PendingReview`; `DeployTemplate` treats anything below `Published` as author-only.
- Admin review surface: `GET /api/marketplace/templates/pending`, `POST .../{id}/approve` (→ `Published`, `IsVerified = true`, stamps reviewer), `POST .../{id}/reject` (→ `Rejected` with a required reason). Both refuse anything not currently `PendingReview`.
- Rejection goes to a `Rejected` status with a visible reason (Decision: author edits and republishes, re-entering review) — not silently back to `Draft`.
- Edit-after-approval is closed by **versioning** (superseded the original slice-1b re-review): a published community template is immutable in place — every change (payload, cosmetic, or artifacts) is refused at the update and artifact endpoints and must go through a **draft revision** opened with "New version". The revision shares the parent's slug (a partial unique index excludes revisions), is reviewed like any submission, and on approval its payload is promoted **onto the parent in place** (same id/slug/reviews/deploy history); the live version stays listed throughout. At most one open revision per parent (idempotent).
- Admin review **frontend** (`admin-templates.js` + nav/page wiring): a "Template Review" page listing the queue, each card expandable to its full deployable payload, with inline approve / reject.

**Definition of done — met:**
- Community templates can no longer self-publish; reaching `Published` requires an admin approve action, and that's the *only* path.
- Approve/reject transitions are guarded (must be `PendingReview`); the publish-time pre-filter (`VerifyArtifactsAsync` + `ValidateTemplateAsync`) still runs before `PendingReview`.
- The amplification surface is closed on both ends: unreviewed content can't go live, and a published template can't be silently swapped — it's immutable in place, and any change is reviewed as a draft revision before it promotes onto the live version.

---

### Phase 4 — Abuse Reporting + Manual Queue
**Goal:** Reactive intake and a human-decided action queue.
**Depends on:** Phase 2 (its action buttons call takedown).
**Build:**
- Public unauthenticated `POST /api/abuse` with the spec schema; generated reference IDs (`ABU-YYYY-NNNNN`).
- `AbuseReports` collection.
- Deterministic category→priority/SLA map (no AI): CSAM=P0/2h, malware_c2=P1/4h, illegal_marketplace=P1/8h, dmca=P2/48h, tos_violation=P3/72h, spam=P4/best-effort.
- `GET /api/admin/abuse` ordered by urgency, showing the reported resource and the wallet's `EnforcementActions` history; actions (dismiss / warn / takedown) call Phase 2.

**Intake is intentionally anonymous.** A report triggers nothing on its own — it is inert until an admin reviews and acts, so the verification boundary is admin review, not the reporter's identity. Requiring accounts to report would suppress exactly the reports that matter most (a CSAM reporter is often a victim or witness with no account) while adding no safety the human step doesn't already provide. Endpoint abuse (spam / false reports) is bounded by the rate limit + validation and by priority ordering (a flood of low-priority reports can't bury a P0), with admin dismissal as the backstop.

**A `dmca`-category report here is a complaint, not a valid DMCA notice.** Anonymous intake can't satisfy 17 U.S.C. §512(c)(3) (complainant identity + contact, good-faith-belief statement, statement under penalty of perjury, signature). Until Phase 5, treat `dmca` reports on their illegality / TOS merits — do **not** action one *as a formal DMCA takedown*. The notice-validity fields and counter-notice flow are Phase 5's job.

**Definition of done:**
- Anyone can submit a report and receives a reference ID + SLA.
- The admin queue orders by urgency and surfaces prior enforcement history.
- Takedown from the queue produces a linked `EnforcementActions` record (`reportReference` set).

**Status: ✅ built (2026-07-08)** — all three DoD points met, verified end-to-end by `tests/test-abuse.sh` (26 checks incl. the destructive takedown and the report→enforcement reference link). Two shapes worth recording: `reportReference` rides the existing `EnforcementAction.Reference` field (no new field), and "warn" and "dismiss" share one mechanism (close without withholding service) because there is no notification seam to reuse. See the 2026-07-08 build-log entry.

---

### Phase 5 — DMCA (no new code — operational/legal)
**Goal:** Section 512 safe-harbor process. **No new code** — the mechanism is legal + operational, not a build.
**Depends on:** Phase 1 (repeat-infringer clause), Phase 4 (intake + queue), and the Designated Agent filing (§2).
**Process (not code):**
- Intake reuses the **Phase 4** queue as-is — a DMCA complaint arrives as a `category=dmca` report (P2/48h) or via the agent's published contact channel. No new endpoint.
- A **valid** notice under §512(c)(3) — complainant identity + contact, good-faith-belief statement, and a statement under penalty of perjury with signature — is verified by the admin/counsel handling it. An anonymous `dmca` report missing these is a complaint, judged on TOS/illegality merits, **not** actioned as a formal DMCA takedown (see the Phase 4 note).
- Takedown and counter-notice (restore after 10–14 business days unless the claimant files suit) run through the **existing** enforcement and the manual queue — admin actions, not new code.

**Definition of done:**
- The **Designated Agent** is filed with the Copyright Office (the load-bearing item — without it there is no safe harbor).
- The repeat-infringer policy is in the ToS (Phase 1) and applied through the existing enforcement.

---

### Phase 6 — CSAM Hash Matching, Targeted On Cause (hardest, last)

> **RE-SCOPED 2026-07-17 (Decision 18).** This phase was written as *proactive
> fleet-wide scanning* and is now **targeted on cause**:
> **report → hold + preserve → targeted hash check → human decision → law
> enforcement.** Read the whole section through that lens: the pipeline steps
> below describe the superseded per-cycle design and are kept for their
> reasoning (mount discipline, the result-gate trap, the layer analysis — all
> still true), **not as a build spec.** Decisions 9 and 15 are superseded; D1 is
> moot. **Where a step conflicts with Decision 18, Decision 18 wins.**

**Status:** 🟡 **Pass 1 built and verified (2026-07-08 → 10)**, then partly
reverted by Decision 18. **Kept:** the `ICsamScanner` seam + honest
`NullCsamScanner` (unchanged — it already takes a `frozenDiskPath` and owns its
own read-only mount, which is exactly right for a held VM's quiescent disk), the
`csam-report` → P0 queue → protective-suspend chain with host fencing,
delete-while-held at the service boundary, and the single-exit merge-back fix (a
real bug regardless). **To revert:** fleet-wide enrolment (`RF > 0` returns to
the `LazysyncDaemon` filter), the result-gate in `SyncVmAsync`, the
blockstore-decoupling (a replication-only cycle *should* skip with no
blockstore), and the `lazysync.json` scan record. **Not to build:** the D1 dirty
bitmap — it answers "did anything change since the last cycle?" and there are no
cycles.
**Built (pass 2b, 2026-07-18):** the admin-invoked single-VM chain — `scan-vm` on
one held VM, gated on cause, result on the report — proven end to end with the stub.
**Remaining:** the real matcher behind the seam (gated on a provider agreement —
vendor-agnostic; §2), the reporting procedure (gated on clearinghouse registration
+ counsel), and the deferred quarantine pass (step 3a / D2). The socket is wired and
honest; what plugs into it is what's left.
**Goal:** Confirm or clear a *specific* CSAM report about a *specific* VM
**without any human ever seeing the material** — which is the one thing the
reactive path could not do, and the whole reason to have a matcher.
**Depends on:** Phase 2 (audit + blacklist on confirmation). External: a hash-matching provider agreement + a clearinghouse reporting account (§2 — provider and clearinghouse both follow from the jurisdiction question, unanswered).
**Layer note:** node-FS is the correct layer by elimination, but it is an **inherently partial** control. It sees decoded whole files written to a tenant overlay — and nothing else: blind to guest-side LUKS/dm-crypt/LVM, to content served from memory or over the (encrypted) network, to novel/AI-generated material in no hash database, to containers (no overlay), and to a VM that dies before its first scan cycle. Expanding the surface to memory/network does **not** help and is the wrong move: perceptual hashing needs decoded whole files (unavailable from RAM or ciphertext), the feared GPU-generation case is both never-on-disk *and* novel (nothing to match), and content-level memory/network interception is a wiretap posture the law does not require (§2258A imposes no general-monitoring duty). So node-FS is one layer in a set — template-publish scan (Phase 3, central, highest-leverage), reactive abuse reports (Phase 4, P0/2h — the front line for everything inspection can't reach), and deterrence (wallet + bond + traceability + enforcement). Never presented as a guarantee.

**First pass vs. deferred (scope discipline — simple, effective, honest).** *(Decision 18 changes the containment argument, not the conclusion.)* Scanning no longer precedes replication, so a match may be found on material that **has already replicated** — Decision 9's "it never leaves the origin" no longer holds. What holds instead: a targeted scan runs only *after* a hold, and the hold has already force-stopped the VM and frozen its disk, so nothing further replicates from the moment of the report. Containment for this pass remains **hold + preserve** (both built). Replica cleanup for material already pushed is exactly the deferred quarantine pass (D14) — which Decision 18 makes *more* relevant, not less, and which stays deferred on the sealed evidence store (counsel).
- **This pass (buildable now; only open item is D1):** (1) `ICsamScanner` seam + honest `NullCsamScanner`; (2) fleet-wide enrollment (Decision 15); (3) the result-gate (Decision 9) — `match → suspend + preserve + report`, else `RF>0 → replicate`; (4) `csam-report` → Phase 4 P0 queue → `SuspendVmAsync` + audit. The real matcher stays gated on a provider agreement + the reporting account (§2).
- **Deferred to a later pass (named, not hidden):** replica quarantine by CID declaration (step 3a / Decision 14) and its **sealed evidence store (D2)**. These cover only what the live scan *can't* — **retroactive** hash-list hits, the **pre-scanner backlog**, a **bypassed origin** — for which the **reactive abuse path (Phase 4, P0)** is the honest interim control. The design is kept (below + Decision 14) for when it's picked up; it is not built now.

**Build (staged):**
1. `ICsamScanner` interface + honest stub — **`IsClean = true` but the file/VM state is recorded as `NotScanned`, never `Clean`** (a matcher-less stub must not manufacture coverage). Enrolled per Decision 15 over **every tenant VM**, not only the `RF>0` lazysync seam: for `RF>0` it runs on the frozen snapshot ahead of `PushBlocksAsync` (Decision 9); for `RF=0` it runs as a detection-only pass on its own change-source. Lands the integration point with zero behaviour change. *(✅ Built, pass 1 — as-built shape: the scanner returns an `Overall` outcome rather than a boolean, receives the frozen **disk path** and owns its own read-only mount (so the stub never mounts), and the caller clamps any `Clean` to `NotScanned` while `Enabled == false`. See the build log.)*
2. **VM hold/suspend primitive — already built (see §7), reused here.** The plan originally called for `VmStatus.Suspended` lifecycle transitions; per Decision 10 this is instead the orthogonal `VirtualMachine.ComplianceHold` flag, built end-to-end and hardened: admin suspend-vm/resume-vm, force-stop on hold, owner cannot restart, persisted on the node and gated at the VM manager, survives node restart, and is not revived by autostart, the health watchdog, re-enforcement, or migration. Phase 6 only needs to *call* `SuspendVmAsync` on a confirmed match — the hold mechanism itself is done. (Deletion-blocked-while-held: ✅ built in pass 1 at the **service boundary** — `VmService.DeleteVmAsync` refuses a held VM, covering cleanup/takedown callers, not just the controller.)
3. Real scanner: short-circuit when no media files changed (per the file map — **not** replication's `changedChunks`, which `RF=0` VMs don't produce); otherwise mount the frozen snapshot via **libguestfs/guestmount (`LIBGUESTFS_BACKEND=direct`)** — reusing the `CloudInitCleaner` pattern, **never** a host-kernel nbd mount of adversarial FS; per-file diff over magic-byte-typed image/video files against a persisted `{ path → size, mtime, hash }` map; read each genuinely-changed whole file; submit **hashes only** to the chosen hash-matching provider (§2 — the seam is provider-agnostic; only hashes ever leave the node). A file too large to hash within budget resolves to `Unscannable` (never `Clean`) and falls to the reactive path — a per-file cap keeps one huge file from stalling the cycle, complementing Decision 9's per-cycle defer. Scan state is `NotScanned → Clean | Match | Unscannable`; none is ever silently upgraded to `Clean`.
3a. **[DEFERRED — later pass] Replica quarantine by CID declaration (Decision 14).** *Not in the first pass: Decision 9 means a live-scan match never replicates, so there is nothing to quarantine now; this covers only the retroactive / backlog / bypassed-origin cases, held for a later pass with the reactive abuse path as the interim control.* Suspending a matched VM halts *further* replication (lazysync excludes held VMs), but already-replicated blocks stay announced/fetchable — and per Decision 9 that only happens in the retroactive / pre-scanner-backlog / bypassed-origin cases, always discovered externally to the holder. So quarantine is keyed on **CID, not VM**: an **authenticated admin endpoint declares offending CID(s)** → the orchestrator broadcasts them on a signed, anti-replay GossipSub topic (mirroring the proven `vm-deleted` path) → every subscriber node holding a declared CID **moves the block out of the live blockstore into a sealed store** (serve-deny + GC-exemption fall out for free; announce decays on the ~24h provider TTL once dropped from the reprovide pass) → the CID enters a **durable denylist** refusing it on future publish/replicate. Keying on CID dissolves the shared-block policy (every holder of a known-CSAM CID quarantines). Needs the same HMAC signing + audit trail + human-in-the-loop as `vm-deleted`. Open design question (this later pass): the **sealed evidence store** (custody/counsel).
4. Replication gate per Decision 9: block the push on a **Match** (contain, never replicate); **defer** the cycle if the scan didn't finish in budget (retry, surfaced via the existing `LazysyncStatus` field, not a new flag); otherwise a completed non-match — including `NotScanned` while no matcher is wired — proceeds to the `RF>0` push. Replication is never blocked merely by the absence of a matcher.
5. Orchestrator endpoint: **as built (pass 1), superseding this step's original routes** — `POST /api/compliance/csam-report`, `[Authorize(Roles="node")]`, node identity from the JWT `node_id` claim (never the body), auto-suspend **fenced to the VM's authoritative host** so a forged report cannot suspend arbitrary VMs (non-host reports still queue for the human). No parallel `/api/admin/vms/{id}/suspend|unsuspend` and no 501: the audited, human-in-the-loop `/api/admin/compliance/suspend-vm` / `resume-vm` (Phase 2) already provide that surface, and no automated path calls resume — which is the property the 501 was meant to protect.

**Enforcement (non-negotiable):** no automated action. A hash match suspends the VM (protective, reversible) and alerts a human; NCMEC reporting + wallet blacklisting happen **only after human confirmation**. Protects against false positives and adversarial poisoning.

**Definition of done:**
- Quiet cycles (no changed media) incur no scan cost.
- Scanning never mounts an untrusted guest FS on the host kernel.
- A match suspends the VM and preserves the overlay; the VM cannot be resumed or deleted by user/automated paths.
- No NCMEC report or blacklist is ever written without a recorded human confirmation in `EnforcementActions`.
- Replication is gated on the scan **result**: a `Match` is never replicated (contained at the origin by suspend + overlay preservation; quarantine of *already-replicated* blocks is a deferred later pass — Decision 14); a scan not finished in budget defers and is visible via `LazysyncStatus`; a completed non-match (`Clean` / `Unscannable` / type-skipped) replicates. Replication is **never** blocked merely because a matcher isn't wired — the honest `NotScanned` stub-state still replicates (else the stub would halt the platform).
- Every tenant VM with a writable overlay is scanned regardless of `ReplicationFactor` (Decision 15); `RF=0` VMs are not silently exempt. Containers and system VMs are explicitly out of the node-FS surface, not accidentally missed.
- Scanner state is only ever `NotScanned`, `Clean`, `Match`, or `Unscannable` — no path renders "not scanned" or "couldn't scan" as `Clean`, and no external/compliance claim represents stub-clean as coverage.

---

## 5. Documentation Fix (do alongside Phase 6 or earlier)

Correct `PROJECT_FEATURES.md` §10 CSAM subsection: replace "hash-based detection at Block Store ingestion / `NcmecHashService.cs` / `CsamQuarantineService.cs`" with the node-level filesystem scanning approach from `COMPLIANCE.md`. The block-store approach is technically infeasible and must not be built.

---

## 6. Cross-Phase Notes

- **Forward-compat with encryption-at-rest:** because the CSAM scan runs on plaintext before push and defer only postpones push, a future DEK/AES-256-GCM step slots in between scan and push without reopening Phase 6. **Open question when that step lands — CID = `hash(plaintext)` or `hash(ciphertext)`?** `hash(plaintext)` leaves a fetching node unable to verify ciphertext against the CID without the key (breaks BitSwap integrity); `hash(ciphertext)` gives the same file different CIDs under different VM keys (loses cross-VM dedup, and re-keying re-addresses every block). A real fork — convergent encryption vs. per-VM keys vs. verify-by-other-means — to settle before building encryption. The scan is unaffected (pre-encrypt regardless).
- **Single gate, many stores:** KISS is preserved by one predicate (`IsWalletBlockedAsync`), not by forcing one store. Two stores for two genuinely different concepts is alignment, not duplication.
- **Audit is the evidentiary spine:** `EnforcementActions` is append-only and retained indefinitely. Every enforcement path (takedown, abuse action, CSAM confirmation) writes to it.

---

## 7. Build Log

Dated record of what has actually landed, so status is read from here rather than re-derived. Verified against `DeCloud.Orchestrator` and `DeCloud.NodeAgent`.

### 2026-06-27 — Phase 1, Phase 2 core, and the single-VM compliance hold

**Phase 1 — Terms of Service.** `TosAcceptance` + `TosService` + `TosController`; EIP-191 signature verification; VM-create ToS gate (fail-closed when the document is absent). Remaining: ToS text + repeat-infringer clause (counsel). Re-sign grace: settled — none (Decision 16).

**Phase 2 — Enforcement Core.** `IWalletBlocklistService` (singleton, owns `blocked_wallets` + `enforcement_actions`, `IsWalletBlockedAsync`, source-scoped denylist, bulk import, append-only audit); `EnforcementService` (scoped facade); `BlockedWallet`/`BlockSource`, `EnforcementAction`/`EnforcementActionType`; `AdminComplianceController` + `admin-compliance.js`. Verify the `RegisterNodeAsync` and `PublishTemplateAsync` chokepoints (the create gate is wired).

**Single-VM compliance hold (orchestrator).** `VirtualMachine.ComplianceHold` (orthogonal bool — Decision 10); `VmService.SetVmComplianceHoldAsync` (refuses System VMs, force-stops if active, persists the hold on a field heartbeat/lifecycle sync never touches); `EnforcementService.SuspendVmAsync`/`ResumeVmAsync` (each writes an `EnforcementAction`); `AdminComplianceController` `suspend-vm`/`resume-vm`; heartbeat re-enforcement re-issues a force-stop if a held VM reports Running, deduped so a flapping node can't burst force-stops.

**Single-VM hold (node) — the hardening chain.** A held VM was repeatedly revived by independent node-side actors; each path was found from node diagnostics and closed in turn:
- *Re-enforcement dedup* — a held VM reported Running always skips the Running transition (ingress never re-registered), and the force-stop re-issue is suppressed while a stop is already in flight.
- *Autostart disabled* — held VMs get `virsh autostart --disable`, so libvirt does not auto-start them on host/`libvirtd` restart while the orchestrator is down.
- *Health-watchdog skip* — the watchdog skips held VMs instead of "healing" them.
- *Persisted hold + VM-manager gate* — `ComplianceHold` is persisted in `vms.db` (schema **v9**); `StartVmAsync`/`RestartVmAsync` refuse a held VM (`VM_HELD`); the flag loads from the DB before any background actor runs, closing the **startup race** where the watchdog's first cycle fired before the first heartbeat populated the in-memory held set. Authoritative `StartVm` (an orchestrator command, only sent when not held) clears the hold first — the "suspension-release" exemption.
- *Migration exclusion* — held VMs are excluded from the node-offline migration scan, because the hold is node-local and does not travel in `CreateVmPayload`; without this a held VM whose node went offline would be re-created and started on the target.

**Migration-framework fix (incidental, important).** The node DB's migrate path never stamped the schema version after `MigrateSchema` (only the fresh-DB path did). The first real migration (v8→v9) therefore re-ran on every boot and crash-looped on `duplicate column name`. Fixed by stamping the version after a successful migration (restoring the run-once invariant for *all* future migrations) and making the `ADD COLUMN` idempotent. Latent bug surfaced by the first non-empty migration.

**Watchdog boundary change (Decision 11).** The health watchdog is now gated on `Status == Running`: it reboots hung *Running* guests but never `virsh start`s a *Stopped* domain. This is the node/orchestrator authority boundary, and it subsumes the held case.

### 2026-06-27 (later) — chokepoint gates, operator-node takedown, replication hold guard

**Three-chokepoint gate completed (2I).** `CreateVmAsync` was the only chokepoint enforcing `IsWalletBlockedAsync`. Wired the other two: `TemplateService.PublishTemplateAsync` (inject the blocklist; refuse a blocked author before artifact verification) and `NodeService.RegisterNodeAsync` (STEP 1.7 gate after signature freshness, before node-ID computation). Phase 2's three-chokepoint DoD is now met.

**Operator-node takedown, slice 1 — suspend + login gate.** `EnforcementService` now (via `DataStore`) suspends every node a blocked wallet operates: `IsSchedulingReady = false` + `NodeStatus.Suspended`, wired into `SuspendAsync`/`BlockAsync` and reversed by `UnsuspendAsync`/`UnblockAsync` only when the wallet is no longer blocked by *any* source. `NodeService.LoginNodeAsync` refuses a suspended/blocked operator (`InvalidOperationException` → `LOGIN_REJECTED`), and since `IsSchedulingReady` is only ever set true by login, that one gate is the complete re-enforcement. Behavior change: a *targeted* `BlockAsync` now withholds service (bulk import stays data-only). Verified the scheduler honors both flags (FILTER 1 / FILTER 1.5), including targeted marketplace deploys.

**Operator-node takedown, slice 1b — withhold settlement (Decision 13).** Payout settles on-chain only through `GetPendingSettlementsAsync` → the settlement loop. Injected the blocklist there and skip any batch whose node (payee) wallet is blocked. Records stay unsettled (reversible). Single chokepoint, so no executor-side change.

**Operator-node takedown, slice 2 — graceful drain (Decision 12).** `ScanMigratingVmsAsync`: broadened the evacuation node-set from `Offline` to `Offline | Suspended`, and added a compliance-drain block that transitions a suspended node's replicated, confirmed-replica (`Protected`/`Replicating`), non-held tenant VMs from `Running` to `Error` so the existing migration pipeline evacuates them. Reuses target selection, retry/backoff, and the `Unrecoverable` terminal state wholesale. Ephemeral VMs left running (→ `Lost` at cutoff); unconfirmed replicas left to finish seeding on the live source.

**Replication hold guard (Decision 14).** `LazysyncDaemon.RunCycleAsync` now excludes `!ComplianceHold` explicitly, so a held VM stops replicating the moment the node sees the hold rather than waiting for the force-stop to land (closing the propagation-window where a held-but-still-running VM could keep pushing/spreading blocks). The compliance-migration candidate in `ScanMigratingVmsAsync` got the explicit `!ComplianceHold` clause too, so all three migration entry points read identically.

**Operator-node takedown, slice 3 — hard cutoff (Decision 12).** `NodeService.CutoffSuspendedNodeAsync` terminalizes leftover tenant VMs (ephemeral → `Lost`, unconfirmed → `Unrecoverable`) then reuses `DeregisterNodeAsync` (JWT revoke + record delete). Guarded twice: a cheap in-memory "still draining?" pre-filter in the scan, then an authoritative re-check against the **manifest** (`ConfirmedVersion`), not the race-prone `LazysyncStatus`, before the irreversible deregister — defers if any leftover replicated VM still has a confirmed replica. No timer; the existing command-timeout sweep guarantees the drain set empties. The JWT is kept live through the drain so a deleted `NodeId` never strands a VM.

**Immediate-cutoff admin override.** `POST /api/admin/compliance/cutoff` → `EnforcementService.CutoffOperatorNodesNowAsync` → `NodeService.CutoffSuspendedNodeNowAsync`, which forces every running VM on a suspended node into the offline-DR path now (`MarkNodeVmsAsErrorAsync`): ephemeral/unconfirmed lost at t=0, confirmed migrated from the DHT replica. The node stays Suspended and slice 3 deregisters it once drained — "immediate" collapses the grace, not the ordering, since a same-instant deregister would strand the recoverable VMs. A deliberate second admin action, not a flag. Audited as `TerminateVms` with a `mode=immediate-node-cutoff` tag.

### 2026-06-27 (Phase 3) — template review gate

**Slice 1 — the invariant.** `TemplateStatus` gained `PendingReview`/`Rejected` (appended, so 0/1/2 serialization is unchanged); `VmTemplate` gained `ReviewedBy`/`ReviewedAt`/`RejectionReason`/`AiAssessment` (nullable, AI triage reserved). The gate is enforced at the service boundary: `CreateTemplateAsync` forces a community template off `Published`; `PublishTemplateAsync` routes community → `PendingReview` (platform → `Published`); `UpdateTemplateAsync` clamps a non-admin off `Published`/`PendingReview`; `DeployTemplate` treats anything below `Published` as author-only. Marketplace listing already filtered `Published + Public`, so no change there. JS `STATUS_TO_STR` got the two labels.

**Slice 2 — admin review surface.** `ApproveTemplateAsync` (→ `Published`, `IsVerified = true`, stamps reviewer) / `RejectTemplateAsync` (→ `Rejected`, required reason) / `GetPendingReviewTemplatesAsync`; `DataStore.GetTemplatesByStatusAsync` (FIFO); `MarketplaceController` admin endpoints `GET templates/pending`, `POST {id}/approve`, `POST {id}/reject`. Both mutators refuse anything not currently `PendingReview`. (Build break en route: slice-2 Edit 3 was misapplied to `TemplateService.cs` — the `GetTemplateBySlugAsync` anchor exists in both files; corrected by moving the query to `DataStore` and restoring the wrapper.)

**Slice 1b — edit-after-approval re-review (superseded by versioning, 2026-06-28).** The original approach reset a live template to `PendingReview` on a deployable-payload edit (detected via a `DeployableSignature()` comparison of cloud-init/image/ports/variables/env), pulling it from the marketplace until re-approved. Versioning replaced this: a published template is now immutable in place and edits fork to a reviewed revision, so the live version is never pulled. The reset and `DeployableSignature()` were removed. See the 2026-06-28 entry.

**Admin review frontend.** `admin-templates.js` + nav/page wiring in `app.js`/`index.html`: a "Template Review" page listing the queue, each card expandable to its full deployable payload (cloud-init, image, ports, variables, artifacts), with inline approve / reject. Reads `MarketplaceController`'s raw responses directly (not the `ApiResponse` wrapper).

### 2026-06-28 (Phase 3) — template versioning + hardening

**Draft-revision versioning (supersedes slice 1b).** A published community template is immutable in place; changes go through a draft revision. `VmTemplate.ParentTemplateId` (nullable, `[BsonIgnoreIfNull]`) links a revision to its parent. `ReviseTemplateAsync` (owner-only; parent must be `Published` community) JSON-clones the parent into a `Draft` revision — at most one open revision per parent, returned idempotently. The revision shares the parent's slug: `idx_slug` became a **partial** unique index (`PartialFilterExpression: ParentTemplateId $exists false`) so revisions are excluded from slug uniqueness, with a boot migration that drops the legacy non-partial index. `ApproveTemplateAsync` gained a promote branch — for a revision it copies the parent's identity/history/curation forward, saves over the parent id, and deletes the revision (parent deleted mid-review → publishes standalone). `DeleteTemplateAsync` cascade-deletes open revisions.

**Published templates immutable at every door.** `UpdateTemplateAsync` refuses any non-admin edit of a published community template (the slice-1b signature comparison removed); the three artifact endpoints (`AddArtifact`/`UpdateArtifact`/`RemoveArtifact`) return 409 with the same rule, since they bypass `UpdateTemplateAsync`. Frontend: a published card shows Show + Delete (no direct Edit); New version opens the revision in the edit modal.

**Field-preservation consolidation.** The "restore fields the edit form doesn't send" logic lived in three copies (controller, service pre-validation, service preserve-block), and the slug / `AuthorName` defect surfaced at each. Collapsed into one `RestoreServerOwnedFields(incoming, existing)` — the single definition of server-owned-on-update fields (author identity, `ParentTemplateId`, `CreatedAt`, `Revision`, deploy counts, ratings, artifacts) — applied before validation at each layer that validates. Root cause of the recurring "revision slug rejected" / "AuthorName reserved" errors: validation ran on the raw PUT body before the restore, at both the controller and the service; both now restore first. Audit added `Revision` (was resetting to its model default on edit) and confirmed `Artifacts` must stay restored (the edit form sends an empty list). `ReviseTemplateAsync` also heals a legacy reserved `AuthorName` (a community template that picked up the `"DeCloud"` default before AuthorName was preserved) so a new version passes the reserved-name check on publish.

**Author-side lifecycle + details.** `my-templates.js`: `PendingReview` locks to Cancel-only; `Rejected` shows the reason with Resubmit; a published template and its in-progress revision render as a **single card** (the revision panel carries its own Publish / Edit / Discard); a read-only details modal ("Show") carries the New version action. `CancelReviewAsync` (author withdraws `PendingReview` → `Draft`). The now-dead `DeployableSignature()` was removed.

### 2026-07-08 (Phase 4) — abuse reporting: intake → queue → enforcement

**Anonymous intake.** Public `POST /api/abuse` (`[AllowAnonymous]`) files an `AbuseReport` into `abuse_reports` with a per-year `ABU-YYYY-NNNNN` reference (atomic counter in `abuse_counters`) and a deterministic category→priority/SLA map (`AbuseTriage`, no AI). Fails closed: strict schema + field caps + a 16 KB body cap, and — since the app had no rate limiter — a .NET built-in per-IP limiter scoped to just this endpoint (`AddRateLimiter` / `[EnableRateLimiting("abuse-intake")]`, 5/min). Intake stores only the reported pointer + text, never fetched content (CSAM-safe). Self-contained store mirroring `WalletBlocklistService`.

**Admin queue + resolve.** `GET /api/admin/abuse` returns open reports (priority then age), each joined with the target wallet's `GetActionsAsync` enforcement history (deduped per wallet). `POST /api/admin/abuse/{ref}/resolve` — dismiss / warn close the report without withholding service (distinguished by the note); takedown calls the existing `IEnforcementService.SuspendAsync`. Threading the report reference into the audit record is the only Phase-2 change: `SuspendAsync`/`SuspendVmAsync` gained an optional `reference` flowing into the existing `EnforcementAction.Reference` (backward-safe; the two positional callers name their `ct:`).

**Admin UI.** `admin-abuse.js` — an "Abuse Reports" page mirroring `admin-templates.js`, wired through `app.js`/`index.html` like the other admin surfaces (revealed by `applyAdminVisibility`, enforced server-side). Priority badges + target enforcement history per report; dismiss / warn / takedown, takedown behind a confirm.

**A 500-bug fix surfaced by the tests.** The global `ErrorHandlingMiddleware` flattened `BadHttpRequestException` (which carries 413/400) to 500, so oversized/malformed requests returned 500 app-wide; added a case that honors the carried status.

**Verified** end-to-end by `tests/test-abuse.sh` (26 checks, incl. the real suspend → audit-link → unsuspend cycle). Deliberately not built: user notification for "warn", VM-scoped takedown (a variant of the wallet suspend), and DMCA notice validity (Phase 5).

### 2026-07-08 (Phase 6) — CSAM design reconciled & integrated (design, not built)

Reconciled the Phase 6 design against `COMPLIANCE.md` §3 and the current code, and folded the result into this plan (the standalone reconciliation note is retired — this document is the single source). No Phase 6 code shipped; it remains gated on external prerequisites (§2: Microsoft CSAM API, NCMEC).

- **Fleet-coverage correction (Decision 15).** The scan was scoped to the `RF>0` lazysync seam, leaving `RF=0` (ephemeral) VMs unscanned — a safety property riding a durability opt-in. Inverted: scan every tenant VM; replication + Decision 9's gate is the `RF>0` tail. Surfaced the `RF=0` change-source question (overlay allocated clusters vs. reintroduced scan bitmap) and the container/system-VM out-of-scope surfaces.
- **Coverage model made explicit** in the Phase 6 layer note: node-FS is one partial layer; memory/network scanning is the wrong move (method + posture + no general-monitoring duty); template-publish, reactive, and deterrence carry the rest.
- **Scan-state honesty:** `NotScanned → Clean | Match | Unscannable`, never silently `Clean`; a per-file cap → `Unscannable` complements Decision 9's per-cycle defer.
- **encrypt × CID** open question recorded against the encryption-at-rest cross-phase note.
- **Correction to my own earlier take:** an "async, replicate-then-scan" reframe I had floated is *wrong* for CSAM — Decision 9's scan-before-replicate (contain before spreading unscanned blocks) is the right axis. Not adopted.

### 2026-07-08 (Phase 6, cont.) — replication-gate correction + plan de-stale

- **Replication gate corrected (Decision 9, Phase 6 step 4, DoD).** "Never publish *unscanned* content" was too absolute — it would halt all replication in the stub era (everything is honestly `NotScanned`) and strand VMs on an `Unscannable` file. Corrected to gate on the *result*: a **Match** blocks + contains; a scan **not finished in budget** defers and retries; a **completed non-match** (`Clean` / `Unscannable` / type-skipped) — and `NotScanned` while no matcher is wired — **proceeds**. Only a positive match blocks the push. The proposed `scan → clean? → rf>0? → replicate` becomes `scan → match? (stop) : rf>0? → replicate`.
- **Enrollment/gate restructure (Decision 15) reflected in the flow docs.** All tenant VMs enter the daemon; the `RF>0` gate moves from *enrollment* to *after* the universal snapshot/scan stage. For `RF=0` the scan uses the file-map change-source, not replication's `changedChunks`.
- **Lazysync doc fixed.** `MIGRATION_SYSTEM_DESIGN.md` §6.1 was a phase behind the code (drive-backup + dirty bitmaps); corrected to Phase J (`blockdev-snapshot` + full `qemu-img convert` + CID-diff, no bitmap) and §6.1.5 marked superseded. A fine-grained replication flowchart grounded in `LazysyncDaemon.cs` is now folded into this plan as **§3.1** (the standalone flow doc is retired — single source).
- **Phase 5 (DMCA) is no new code.** Recorded as operational/legal (Designated Agent + manual notice handling on the Phase 4 queue); the header now points to Phase 6 as the first unbuilt *code* pillar.

### 2026-07-08 (Phase 6, cont.) — downstream replication grounded; Decision 14 quarantine gap found

Grounded the block-store/DHT downstream against the C# code (`BlockStoreController`, `LazysyncManager`, `LibvirtVmManager`, `NodeService`) and the binary's HTTP API surface. Confirmed: the block-store API (`POST /blocks`, `GET /blocks/{cid}`, `POST /blocks/has`, `GET`/`DELETE /owners/{vmId}`, `POST /manifests`), the audit/confirmation loop (sample CIDs → `FindProviders` → `ConfirmedCids` → `ConfirmedVersion` at ≥RF → `Protected`; drain → reseed), and GC (confirmed-remote first, then LRU). Folded the API surface into §3.1.

**Finding — Decision 14 (quarantine) is blocked on unbuilt primitives.** The binary has **no** per-CID serve-deny, **no** DHT announce-withdraw, and **no** GC-pin; the only removal is `DELETE /owners/{vmId}` (a full purge — the opposite of preserve), and GC can evict a block left in place. And blocks have already scattered to the RF-closest other nodes, which keep serving them — so quarantine must be **network-wide**, needing an orchestrator→binary command channel that doesn't exist. Recorded in Decision 14, Phase 6 step 3a, and §3 (missing) as the largest unbuilt piece of Phase 6. Not grounded: the Go binary's GossipSub/bitswap/XOR internals (corroborated by C# comments, not read).

### 2026-07-08 (Phase 6, cont.) — `dht-node` source read; quarantine-channel correction

Read the uploaded `dht-node` Go source (`main.go`, `go.mod`, `build.sh`). It's the libp2p DHT/pubsub infrastructure binary — **not** the block-store binary. Now grounded to high confidence: DHT provider lookup (`/providers/{cid}` → `FindProvidersAsync`, **503-on-indeterminate** so a cold routing table can't fake "0 providers"), XOR proximity (`/proximity/{cid}` = `SHA256(peerId) XOR SHA256(cid.Hash())`, used by the block-store binary for scatter decisions), and the `new-blocks` + `vm-deleted` GossipSub topics (relayed by DHT nodes).

**Correction to the entry above:** I claimed the network-wide command channel "doesn't exist." It does — `decloud/blockstore/vm-deleted` is a live GossipSub topic that propagates a VM-scoped action to every block-store holder mesh-wide. Quarantine reuses this pattern with a new message type (quarantine, not delete); "stop announcing" is mostly "stop re-providing" (provider records expire on TTL). Decision 14, §3, and §3.1 updated. The remaining gap is narrower: the block-store binary honoring a quarantine message as **preserve-not-purge** (serve-deny + stop-republish + GC-pin) — still unread, since that binary wasn't in these files.

### 2026-07-08 (Phase 6, cont.) — `blockstore-node` source read; quarantine estimate revised down

Read the uploaded block-store binary (`decloud-blockstore` — FlatFS + `boxo/bitswap` + four GossipSub topics + LRU GC). The `vm-deleted` path is HMAC-signed + anti-replay; `deleteOwnerBlocks` skips shared CIDs (`cidHasOtherOwners`). **Key structural fact: bitswap and GC both operate only on the live blockstore `n.bstore`.** So the three things I'd called separate new primitives collapse into one move: quarantine = **move offending blocks out of `n.bstore` into a sealed store** — serve-deny (bitswap serves only from `n.bstore`), GC-exemption (GC evicts only from `n.bstore`), and announce-decay (drop from `reannouncePass`; ~24h provider TTL) all fall out of that move — plus a `vm-quarantined` message mirroring the signed `vm-deleted` event. **This revises my earlier "three new primitives, largest unbuilt piece, blocked" estimate down to a well-scoped, preserve-not-purge sibling of a proven path.** Decision 14, Phase 6 step 3a, §3, and §3.1 updated. Open design questions: the sealed evidence store, and the shared-block (`cidHasOtherOwners`) policy. *(Honest note: this is the third grounding pass to refine Decision 14 — each read shrank the gap. The lesson is in the plan: don't size unbuilt work from the design docs; read the binary.)*

### 2026-07-08 (D1 clarification) — bitmap-removal cause corrected; concern cleared for scan-only bitmap

Corrected the "bitmap removed as redundant" wording (Decision 15, §3, §3.1, and the `MIGRATION` doc-fix) to the real cause, confirmed with the maintainer: replication moved from *overlay-only* (ship the overlay's changed blocks, tracked by a dirty bitmap) to *full merged-image* capture after overlay-only broke base-image coherence during **cross-node reconstruction**; the full-image + content-hash diff left the bitmap purposeless. **Consequence for D1 (the `RF=0` change-source):** that failure was a replication-reconstruction problem, so it does **not** rule out a scan-only bitmap — a scan bitmap (or an overlay-allocated-clusters read) is a local read-filter that never reconstructs anything cross-node. So both D1 candidates are live; the choice is cost/perf, not correctness.

### 2026-07-08 (D2 clarification) — quarantine scope reconciled with Decision 9; shared-block settled

A maintainer question exposed a latent inconsistency between Decision 9 (scan-before-replicate) and Decision 14 (quarantine already-replicated blocks): if a match never replicates, when is there a replicated offending block to quarantine? Resolved: quarantine is **not** the steady-state proactive path — Decision 9 contains matches at the origin. Decision 14 exists for the cases Decision 9 can't reach — **retroactive** hash-list updates, the **reactive** abuse path, the **pre-scanner backlog**, and a **bypassed/hostile origin** (the knowledge-comes-later cases §2258A targets). This also **settles the shared-block half of D2**: quarantine binds **all** owners of a matched CID (a shared *known-CSAM* block implicates every holder) — it does **not** inherit the delete path's `cidHasOtherOwners` skip — scoped to the blocks that reconstruct the flagged file, not incidental FS-structure blocks. D2's only remaining open item is the **sealed evidence store** (custody/counsel). Decision 14, Phase 6 step 3a, and §3 updated.

### 2026-07-08 (Decision 14 redesign) — quarantine keyed on CID, not VM

A maintainer observation sharpened the design: since scan-before-publish means an offending block is only ever replicated in the retroactive / backlog / bypassed-origin cases — all discovered *externally* to the holder — the trigger should be an **admin declaration of offending CID(s)**, not a VM-scoped event. Rekeyed quarantine from the VM (`vm-quarantined`, mirroring `vm-deleted`) to the **CID**: an authenticated admin endpoint declares offending CIDs → signed anti-replay GossipSub broadcast → every subscriber node holding the CID does the move-to-sealed + adds a **durable CID denylist** entry (refusing re-publish/re-replicate). This is strictly better: it matches how detection actually learns (a hash hit), is owner-agnostic (catches every holder, including unknown ones, and content that outlived its VM), unifies the proactive and retroactive paths into one primitive, and **dissolves the shared-block question** (acting on content, every holder quarantines by definition — no `cidHasOtherOwners` skip). Same effort as the VM-scoped version, less policy. Security-first: the declare-CID endpoint is a powerful mesh-wide lever — HMAC-signed, audit-trailed, human-in-the-loop (matches the locked no-automated-CSAM-action rule). Decision 14 rewritten, Phase 6 step 3a and §3 updated. D2's sole open item stays the sealed evidence store.

### 2026-07-08 (Phase 6 scoping) — first pass = active scanning only; quarantine + D2 deferred

Scoped the first Phase 6 build to **active CSAM scanning only**, on the maintainer's call for simple/effective/honest. Because Decision 9 means a live-scan match never replicates, first-pass containment is just **suspend the VM + preserve its overlay** (both built) — so **replica quarantine by CID declaration (Decision 14) and its sealed evidence store (D2) are deferred to a later pass**, explicitly marked in Phase 6 (step 3a), Decision 14 (scope header), and the DoD. The first pass is four buildable items — scanner seam + honest stub, fleet enrollment (Decision 15), the result-gate (Decision 9), and `csam-report` → P0 queue → suspend — with **D1 (the RF=0 change-source) the only open decision**, and the real matcher still gated on the Microsoft CSAM API + NCMEC. The deferred cases (retroactive hash-list hits, pre-scanner backlog, bypassed origin) are named honestly, with the reactive abuse path (Phase 4, P0) as the interim front line — not hidden. The CID-declaration quarantine design is kept intact for when that pass is picked up.

### 2026-07-08 → 10 (Phase 6, pass 1) — active-scanning seam built & verified: enrollment, gate, report chain

> **PARTLY REVERTED by Decision 18 / pass 2a (2026-07-17).** This entry is the
> historical delivery record and is left as written. What survives 2a: the
> `ICsamScanner` seam, the honest `NullCsamScanner`, the honesty invariants, the
> libguestfs discipline, the delete-while-held service-boundary fix, and the
> single-exit merge-back (item 3's "structural fix"). What was reverted: fleet
> enrolment (item 2), the result-gate (item 3), the `csam-report` chain (item 4),
> and the `LazysyncState.CsamScan` record. `test-csam-pass1.sh` / `test-csam-node.sh`
> named below are superseded by `test-compliance-hold.sh` / `test-lazysync-regression.sh`.
> See the 2026-07-17 (late) pass-2a entry.

**The four items (handout `PHASE6_PASS1_IMPLEMENTATION_HANDOUT.md`) are built; nothing from its §7 was built; §8 invariants hold; D1 recorded (Decision 15).**

- **Item 1 — seam + honest stub.** `ICsamScanner` + `NullCsamScanner` (`Enabled=false`; returns `NotScanned`; a config test hook can force `Match`/`Unscannable` but forcing `Clean` is refused). Two deliberate shape changes from the handout's suggestion, which invited finalizing: the result carries an `Overall` outcome (the thing the gate actually keys on) instead of `AnyMatch`, and the scanner receives the **frozen disk path**, not a mount point — the scanner owns its mount, so the stub never mounts (zero cost) and the read-only libguestfs discipline lives in one place. The honesty wiring stays in the caller: `!Enabled` clamps any `Clean` to `NotScanned`. Scan state persists in `lazysync.json` (`LazysyncState.CsamScan`); old files deserialize to `NotScanned`.
- **Item 2 — fleet enrollment (Decision 15).** `ReplicationFactor > 0` moved out of the `LazysyncDaemon` enrollment filter; the replication tail (convert → CID-diff → push → manifest) is gated on `RF>0` after the scan. Containers excluded explicitly (`DeploymentMode.Container`); system VMs unchanged. Also: the cycle **no longer requires a local BlockStore VM** — a missing blockstore defers only the replication tail, never the scan (previously the whole cycle skipped; that would have made the safety scan ride a storage dependency, the exact inversion Decision 15 removes).
- **Item 3 — result-gate (Decision 9).** Only `Match` blocks: suspend-via-report + no push; budget overrun (4-min per-VM scan budget; merge-back is the deadline) defers the cycle with no new flag; `NotScanned`/`Clean`/`Unscannable` proceed. A `Match` is terminal node-side: persisted before the report so a crash can't lose it, re-reported every cycle until acknowledged, push blocked throughout. **Structural fix ridden along:** overlay merge-back moved to a single-exit `finally` guard — the pre-existing `changedChunks.Count == 0` early return skipped `DeleteSnapshotNodeAsync`, leaving an idle VM's overlay live and `disk.qcow2` frozen. The fixed agent's invariant is proven by the node test (check E: no `lazysync-overlay-*.qcow2` survives a cycle).
- **Item 4 — report → P0 queue → suspend + audit.** New node-authenticated `POST /api/compliance/csam-report` (`[Authorize(Roles="node")]`; node id from the JWT claim, never the body). It files a `csam` report into the **existing Phase 4 queue** via `IAbuseReportService.SubmitAsync` (P0/2h, ABU reference) and applies the protective `SuspendVmAsync` with the reference threaded — **fenced to the VM's authoritative host**, so a hostile/compromised node cannot suspend arbitrary VMs by forging reports (a non-host report is still queued for the human). Route deviates from the plan's `/api/admin/csam-report` because the caller is a node, not an admin — the auth is the substance, the path now says what it is. Delete-while-held moved to the **service boundary** (`VmService.DeleteVmAsync`), covering cleanup/takedown callers, not just the controller (which already refused it).
- **Plan corrections (staleness resolved in favor of the code):** no parallel `POST /api/admin/vms/{id}/suspend|unsuspend` endpoints were added and no 501 — `/api/admin/compliance/suspend-vm` / `resume-vm` already exist, are audited, human-in-the-loop, and covered by `test-abuse.sh`; a 501 unsuspend would have broken a shipped, tested surface to add a gate the admin-only + audited endpoint already provides. Phase 6 step 5 is updated accordingly.
- **Pre-existing defect found by the smoke test, fixed:** every VM-scoped ownership check in `VmsController` (7×) and `VmDirectAccessController` (1×) tested `User.IsInRole("admin")` — lowercase — while the issued role claim is `"Admin"`, so the admin bypass never matched and admins had no authority over user VMs on those endpoints. Failed **closed** (no exposure); fixed to `"Admin"` across all eight sites (the same defect class Decision 8 already documented on `SystemController`). Behavior change shipped with the fix: admins gain working authority over user VM endpoints for the first time. The delete-while-held gate itself was correct all along — it was simply unreachable by an admin.
- **Deliberately not stored:** no orchestrator-side scan-state field. Until a real matcher exists, any externally visible scan field is a coverage claim waiting to be misread; scan state lives node-side. Revisit when the matcher lands.
- **Verified by** `tests/test-csam-pass1.sh` (orchestrator, 8/8) and `tests/test-csam-node.sh` (node-side, 16/16 on 2026-07-10): honest `NotScanned` state, RF=0 enrollment without replication, merge-back invariant, forced-`Clean` refused at startup, `Unscannable` proceeds, and the full forced-`Match` chain (persist → report → host-fenced suspend → `ABU-2026-00001` in the P0 queue, push blocked). The forced-outcome hook applies to **every** VM the node scans — test on disposable-VM nodes only; cleanup requires resetting each test VM's `csamScan` record (see the follow-up below).
- **Still gated externally (§2):** the real matcher (a hash-matching provider agreement) and clearinghouse reporting. The honest external claim remains *"reactive detection + template-publish review"* — not *"proactive CSAM scanning."*

### 2026-07-10 → 14 (Phase 2/6 hardening) — hold propagation via heartbeat; Phase 4 UI

Built alongside the pass-1 deploy (maintainer work, verified against the synced repos 2026-07-14). Extends Decision 10's node-side hold enforcement:

- **Holds ride the heartbeat, both directions.** `NodeHeartbeatResponse` gained `HeldVmIds` — the orchestrator's full held set for that node, every beat. The node diffs it against its previous set and calls `SetComplianceHoldAsync(true/false)` only on change, so holds AND releases propagate continuously and converge automatically after any missed message, restart, or backup restore. The heartbeat was already the desired-state channel; holds are desired state — right seam, no new mechanism.
- **Autostart discipline.** Held VMs get libvirt autostart disabled (`IVmManager.SetAutostartAsync`), closing the one revival path that never needed the orchestrator: a host/libvirtd restart (e.g. `decloud update`) while the orchestrator is down and can't re-enforce. Release restores autostart.
- **Watchdog truce.** `VmHealthService` skips administratively held VMs — a held VM's stale guest heartbeat is by design, and "healing" it just fought the hold in a start/stop loop.
- **Phase 4 frontend.** Admin "Abuse Reports" page (queue + dismiss/warn/takedown) wired into the admin nav; held VMs surfaced on the node dashboard.
- **Repo-sync verification (2026-07-14):** all pass-1 deliverables present in the live repos as designed and as tested; no drift found between the applied code and the build-log claims above.

### 2026-07-16 — documentation audit: spec revised, two defects found, one gap closed

Read `COMPLIANCE.md` and this plan end to end against the synced repos.

**This plan verified clean.** Every load-bearing "built" claim matches live code,
comment-level detail included: the ToS gate (fail-closed on an absent document,
cache keyed on version+hash so a bump auto-invalidates, checked before quota,
never from the token), the five chokepoints, checksum normalization +
source-scoped removal, settlement withheld from blocked payees with records left
unsettled, the rate-limited fail-closed intake with atomic `ABU-YYYY-NNNNN`
references, `AbuseTriage.Map` exactly as specified, the queue's per-wallet
history join, the Phase 3 invariant, all of Phase 6 pass 1, and the heartbeat
hold propagation. No drift between the journal and the code.

**`COMPLIANCE.md` was badly stale, and has been revised.** It predated most of
the locked decisions and was never updated as they superseded it. Four items
were worse than stale — it asserted things that were false or unsafe:
- **Escrow forfeiture as an enforcement power** (in the required ToS clauses,
  the takedown steps, the §10 liability table, the audit `actionType` enum, and
  the checklist). Decision 2 removed it: the contract has **no fund-moving
  function**. A compliance document claiming a capability the contract cannot
  perform misleads counsel and can be quoted back at us. Removed everywhere; the
  spec's §7 now argues why the impossibility is a **regulatory asset**.
- **A host-kernel `qemu-nbd` mount** in the scan pipeline — the exact
  host-security hole the design forbids. Replaced with the libguestfs rule and
  its reasoning (adversarial guest FS, parsed by the host kernel, from an
  unprivileged tenant, on a node hosting others).
- **"Stub implementation returns `IsClean = true`"** — the manufactured-coverage
  failure the honesty invariants exist to prevent. Replaced with the invariant.
- **A checklist contradicting its own body twice**: "NCMEC hash database
  integration at Block Store ingestion" (the spec's own §3 explains at length why
  that is infeasible — Decision 1) and "**Automated** NCMEC report trigger" (its
  own §3 prohibits automated action). Both struck as **must-not-build**, with the
  reason.

The remaining drift — superseded interfaces/endpoints/schemas (`VmStatus.Suspended`
hold, body-`nodeId` csam-report, the 501 unsuspend, `SuspendedWallets`, the single
takedown route), AI triage written in present tense, encryption-at-rest written
into the pipeline steps, and a template workflow that *understated* what shipped —
was revised to obligation-level text pointing here. The spec's checklist now
reflects real state: every technical pillar built except the matcher; nearly
everything still open is administrative.

**Governance fixed at the root.** Both documents claimed authority — that is not a
stale-document problem, it is a two-authorities problem, and it is why the drift
survived three weeks of active work. Ownership is now explicit in both headers:
**the spec owns the legal framework; this plan owns the design of record.** The
spec no longer names mechanisms it does not own.

**Defect F1 (fixed).** `SystemController.GetPendingCommands` still carried
`[Authorize(Roles = "admin")]` — lowercase. The 2026-07-10 sweep fixed the eight
`IsInRole("admin")` **call** sites; this is the **attribute** form, a different
grep, and the one Decision 8 originally documented. Failed closed (a monitoring
endpoint 403'd for real admins; no exposure). Decision 8 rewritten to cover both
forms and to carry the grep that matches both.

**Gap closed — takedown did not reach templates.** `WithholdServiceAsync` stopped
the wallet's VMs and suspended its nodes but left its `Published` community
templates live, listed, and deployable by everyone else — the publish gate only
refuses *new* publishes by a blocked author. Phase 2's **Build** list named
"archive templates"; its **DoD** did not — so it shipped without the limb and
nothing caught it. *(Lesson worth keeping: the DoD is what gets checked. A DoD
that omits a limb the Build list names will pass green while the limb is
missing.)* Added `ITemplateService.ArchiveAuthorTemplatesAsync` — archives every
`Published` + `IsCommunity` template by that wallet and refreshes category counts
(which tally `Published + Public` only and would otherwise go stale); it lives in
`TemplateService`, not `EnforcementService`, because enforcement asks and
templates decide how. `WithholdServiceAsync` returns a third count that rides the
existing `EnforcementAction.Metadata` (no new action type); fires from
`SuspendAsync` and targeted `BlockAsync`, never from bulk import. Also gated
`ApproveTemplateAsync` on `IsWalletBlockedAsync`: the publish gate ran at
*submit* time, so a wallet suspended while its submission sat in the queue could
be approved straight to `Published` — a takedown undone by an admin's honest
mistake. **Deliberately not reversed on unsuspend:** a node is infrastructure and
comes back; a published template is distribution, and returns only by the author
republishing, which re-enters review. This is the first enforcement limb that is
asymmetric on unsuspend — a future reader will assume that is a bug unless this
paragraph is in front of them. Verified by `tests/test-abuse.sh` (fixture
baseline → archived → delisted → `templatesArchived` on the audit row → approve
refused 409 → still archived after unsuspend; the baseline check exists because
without it the post-checks pass vacuously on an already-archived or Private
fixture).

**Audit item C1 settled the same day: no ToS re-sign grace period** (Decision 16).
The spec promised 30 days; the code never had a window and the code is right — a
bump means the old terms are inadequate, so a window would only serve users under
terms already judged inadequate. Document corrected to the code; nothing built.

**Still open from the audit:** the §2 counsel/administrative items, **none of
which are started**. The NCMEC
gap is **live, not theoretical**: the abuse intake is deployed and public, so a
credible report can arrive today, and that is *actual knowledge* — §2258A's
reporting duty attaches to it with no registered channel to discharge it. It is
not blocked on engineering.

### 2026-07-16 (late) — ToS gates at every door; the declaration carries the acceptance

**Reported from testing:** a user could create a template without ever accepting
the ToS. True — the gate lived at exactly one door (`CreateVmAsync`). Phase 1's
DoD said *"a wallet cannot create a VM without a stored acceptance"* and the code
did exactly that, so the hole passed green for months. The frontend gates on entry
(`gateTosAfterEntry`), which is UX only: admin-exempt by design, and invisible to
anyone calling the API. **Second time in one week a DoD narrower than the design
hid an open door** (the first: takedown's missing template limb). The DoD is what
gets checked; a DoD that names fewer doors than the design intends will pass while
the others stand open.

**Gates now sit where the blocklist gates sit** (Decision 17's corollary):
`TemplateService.CreateTemplateAsync` and `PublishTemplateAsync` (community only —
platform templates are admin-authored and exempt, as system VMs are), and
`NodeService.RegisterNodeAsync`. **Not** `LoginNodeAsync`, with a comment saying
why: it runs on every agent start, so gating it would drop the fleet out of
scheduling on a bump.

**The declaration carries the acceptance (Decision 17) — the maintainer's design,
and it replaced a worse one of mine.** I had proposed a separate acceptance check
on registration, which would have sent the operator to the web app to sign a
second acceptance, same wallet, same moment, same act. Putting the ToS version +
hash *inside* the declaration means one signature, and — stronger — it binds the
acceptance to **the exact bytes the operator was shown**, at the moment of
signing. `decloud register` now fetches `GET /api/tos` (public, no auth), prints
the full text, requires a typed `accept`, and folds both lines in. Fetched fresh
every run, never cached: a cached hash would sign terms the operator was not
shown. Fails closed — no terms, no declaration, no registration; an operator must
never be able to register by being offline.

**Three further defects, found by reading the signing path to attach the ToS to
it. Each was a comment describing a protection that did not exist:**

- **Signature freshness was computed and discarded.**
  `ValidateSignatureTimestamp` returns `"VALID"|"EXPIRED"|"FUTURE"|"LEGACY_FORMAT"`
  and never throws; STEP 1.6 called it as a bare statement and **threw the answer
  away**. No freshness was enforced — a declaration signature was valid forever,
  and registration returns an API key, so any leaked signature was a permanent
  credential. Now the verdict is acted on, and the helper hands back the timestamp
  it already parsed (`out signedAtUtc`) so the ToS acceptance records when the
  operator **signed**, not when the request arrived. Parse once, use twice.
  *Watch for:* "signature has expired" reports on real registrations are **not** a
  regression — they are the window working for the first time. The clock starts
  after `accept` and must cover QR → browser → unlock → sign → paste. If that is
  genuinely too tight for a human ceremony, widen the window deliberately; do not
  go back to ignoring the verdict.
- **The declaration was not bound to the facts recorded.** The signature was
  verified over `request.Message` while `Country`, `Region` and `MachineId` were
  read from **request fields** — two independent channels, never compared. An
  operator could sign `Country: TR` and send `Country: DE`: a valid signature by
  the real wallet, and DE recorded as the jurisdiction tenants pay a premium for.
  `NodeLocality` calls the operator's declaration the source of truth for legal
  jurisdiction; it was an unsigned request field. **MachineId was sharper still:**
  `nodeId = f(machineId, wallet)`, so a leaked signature plus an attacker's own
  MachineId would mint a node ID for attacker hardware, registered to the
  operator's wallet, with an API key returned — attacker-controlled hardware
  receiving tenant placements under someone else's identity and liability. New
  STEP 1.9 parses the declared fields out of the signed text (`ReadDeclaredField`,
  mirroring `ValidateSignatureTimestamp`'s existing pattern) and compares all
  three. **Compare, not substitute:** a mismatch is real drift between the agent's
  config and the signed declaration, and the operator should see it rather than
  have it silently resolved.
  **A landmine defused first:** the CLI defaulted `region` to `'unknown'` while
  `NodeMetadataService` defaults to `'default'`. Binding without aligning them
  would have rejected every node with no explicit region. The CLI comment above
  that line claimed *"These must match what the registration request sends… or
  signature verification will fail"* — false twice: verification did not check,
  **and the defaults did not match.** Fixed together; the ToS requirement forces a
  CLI upgrade anyway, which made the format change free.
- **Refusals surfaced as HTTP 500.** `CreateCommunityTemplate` had no
  `UnauthorizedAccessException` case, so a deliberate refusal fell into the generic
  catch and returned `500 "Failed to create template"` — telling the caller *we*
  broke, when in fact *they* needed to accept the terms, with no way to know that.
  Now 403 carrying the reason. Not `Forbid()`: it sends an empty body, the same
  mistake in a different costume (cf. `VmsController.Delete`'s empty 403, fixed
  2026-07-10). Same fix on `PublishTemplate`, where the **blocklist** gate has
  thrown this type since Phase 3 — a blocked wallet's publish has been reporting
  as a crash. A gate whose refusal nobody can act on is as useless as no gate; a
  blocked user seeing "something went wrong" does not file a bug.

**CLI fixes found while wiring it up:** `--orchestrator` had no argparse default,
so `args.orchestrator` was always `None` — invisible because the parameter was
dead (its `: str` hint false since it was written), along with
`DEFAULT_ORCHESTRATOR_URL`. Now resolved `--orchestrator` → the node's own
`appsettings.Production.json` (`OrchestratorClient.BaseUrl`) → the built-in
default, **printing which source was used**: the operator is about to accept
whatever terms that URL serves. The `decloud` wrapper ran `"$wallet_cli" register`
with no `"$@"`, so no flag ever reached the CLI. And four sites used `cmd` +
`local x=$?` under `set -euo pipefail`, where a bare failing command exits
immediately — so the exit code was never captured and every branch after it was
unreachable, including two `rm -f "$cleanup_path"` calls that leaked downloaded
scripts in `/tmp`. Fixed with `local x=0; cmd || x=$?`. Ctrl-C now exits with
*"Cancelled — nothing was written"* rather than a Python traceback: the one moment
we ask an operator for a legal decision is the worst moment to show them what
looks like a crash.

**Verified** by `tests/test-tos-gates.sh` (new): ToS document sanity; unaccepted
wallet refused at template create (403, naming the ToS) and VM create; **accepted
wallet allowed** (the positive control — without it, §3 could pass because the gate
refuses everyone); and the binding proven by replaying a real `pending-auth`
signature with forged country / region / machine, each refused by **STEP 1.9**
rather than by STEP 3's validation. That test is side-effect free by construction:
every mutation uses an invalid value that STEP 3 would reject anyway, so it can
never register anything — it distinguishes bound from unbound by *which* refusal
comes back. **The payoff confirmed:** a wallet that registered a node and never
touched the web flow reads `accepted: true`.

**Not yet exercised** (honest gaps, all needing conditions we did not have): the
`region` default path (the test node has an explicit region); the stale-ToS refusal
(needs a version bump — it will exercise itself the day counsel's text lands, on a
day you are already busy, so force it on staging first); and machine binding
isolated from the country check (staging only — §5c cannot separate them without
risking a real registration if the binding were missing).

**The week's pattern, worth naming.** Eight defects, and not one was visible from
outside: `IsInRole("admin")` that could never match; the same bug in attribute form
that survived the sweep for the first; a takedown limb named in a Build list but
absent from its DoD; a ToS gate on one door of four; a freshness verdict computed
and discarded; a jurisdiction claim signed but unbound; a machine identity unbound;
refusals reported as crashes. **Every one failed closed or failed silent, and every
one had a comment above it describing the protection as though it worked.** They
were not found by testing what we built — they were found by reading the thing next
to it, with the comment deliberately set aside. *A comment asserting a protection
is a claim that needs a test, not documentation.*

### 2026-07-17 — Phase 6 re-scoped: targeted-on-cause, not proactive (Decision 18)

**Nothing was built. This is a decision and a revert plan** — recorded before the
code changes, because the reasoning is the valuable part and reversals without a
written *why* get quietly re-litigated.

**What prompted it.** The choice to incorporate in **Estonia (EU)** forced a
question that had never actually been asked: *is proactive fleet-wide scanning
right, or was it inherited?* It was inherited. The plan was written US-first, and
"scan everything" arrived with the framing rather than from an argument.

**What the EU frame actually says.** DSA Art 8 forbids general-monitoring
obligations, so nothing requires it; Art 7 protects voluntary own-initiative
investigation, so nothing punishes it either. **It is a free choice** — and the
free choice goes the other way, because GDPR needs a lawful basis surviving
necessity and proportionality, and hashing every tenant's files every five
minutes is the hard case to argue when the law does not ask and a reactive
mechanism already exists. Targeted-on-cause is the easy case. (The March 2026
rejection of indiscriminate *voluntary* scanning of messaging turned on exactly
that reasoning; the Council's CSAR position drops mandatory detection in favour of
risk assessment and mitigation. The ePrivacy derogation drama itself does **not**
touch us: it covers interpersonal communications, not hosting, and hash-matching
remains available for hosted environments.)

**The argument that actually decided it, which is not a legal one.** A CSAM report
about a *private* VM was unconfirmable. The only way to check was for a DeCloud
admin to look — a human viewing the material. **Hash matching confirms or clears
the report without any person ever seeing the content.** That is the whole point
of having a matcher, and it only exists on the targeted path. So this is not a
retreat from safety; it is the missing piece of the reactive path we already
built.

**Honest counterweight, recorded so it is not re-discovered as a gotcha:**
reactive detection is *weak* for IaaS. Reports come from people who SEE things,
and nobody sees a private disk. This posture mostly catches what is publicly
exposed. That gap is real and accepted; it is the argument to revisit if the
balance changes.

**Also true, and worth saying plainly:** no IaaS provider scans block storage —
not AWS, Hetzner, OVH, DigitalOcean. The plan had been holding DeCloud to a
standard nobody meets. "Reactive detection + template-publish review" is not a
weak posture; it is the norm, plus a review gate most do not have.

**The tell that it is the right shape: it makes the system smaller.** A hold
force-stops the VM, so a targeted scan reads a **quiescent** `disk.qcow2` — no
overlay, no fsfreeze, no snapshot, no merge-back, no bitmap. That entire
coherence-critical apparatus existed only because we were scanning a *running* VM.
And `ICsamScanner` needs **no change**: it already takes a `frozenDiskPath` and
owns its own read-only mount — a shape argued for on the grounds that the stub
should never mount, which turns out to be exactly right for a held VM's disk. A
seam that survives a reversal of the thing it was built for is a seam that was cut
in the right place.

**Revert list (not yet applied):** `RF > 0` returns to the `LazysyncDaemon`
enrolment filter; the result-gate comes out of `SyncVmAsync`; blockstore-decoupling
reverts (a replication-only cycle *should* skip with no blockstore); the
`lazysync.json` scan record goes. **Keep:** the seam + honest stub, `csam-report`
(it gains the triggering `ABU-` reference and stops being spontaneous),
delete-while-held at the service boundary, host fencing, and the single-exit
merge-back fix — a real bug regardless of who calls the scan. **Do not build:** D1.
A bitmap answers "did anything change since the last cycle?" and there are no
cycles. *(Two days after settling D1 with a careful argument, the question
disappeared. The argument was sound; the premise was not.)*

**Two reversals of my own earlier positions, both for reasons I accept:**
- **Scan state moves to the abuse report.** Pass 1 recorded "no orchestrator-side
  scan-state field: any external field is a coverage claim waiting to be misread."
  Under targeted scanning the result **is evidence for a specific human decision**
  and belongs with the report it answers. The original reasoning was right for the
  design it was written against.
- **The clear-match follow-up dissolves.** The false-positive trap (a `Match` in
  `lazysync.json` blocking replication forever after a dismissal) was created
  entirely by the proactive design and vanished with it — no mechanism needed.
  That is usually the sign a design was carrying weight it did not need.

**Forced by this, and it strengthens the provider application:** the matcher
credential **lives on the orchestrator, never on a node.** Providers vet
applicants precisely so the corpus cannot become an evasion oracle; a key
distributed to anonymous operator hardware defeats that and would be fair grounds
to decline us. Nodes compute hashes; the orchestrator calls the provider.
`ICsamScanner`'s "only hashes leave the node" contract is unchanged — only the
recipient is. The command rides the existing `GetPendingCommands` poll; no new
channel.

**Containment reasoning changes, conclusion does not.** Decision 9's "a match
never leaves the origin" no longer holds — a targeted scan may find material that
already replicated. What holds: the scan runs *after* a hold, and the hold has
already stopped the VM, so nothing further replicates from the moment of the
report. Cleanup of already-pushed replicas is the deferred quarantine pass (D14),
which this makes **more** relevant, not less, and which stays deferred on the
sealed evidence store (counsel).

**Unchanged:** the honesty invariants (a matcher-less build reports `NotScanned`,
never `Clean`), the libguestfs / never-host-nbd discipline, human confirmation
before any report or blacklist. And the external claim — *"reactive detection +
template-publish review"* — is now **more** accurate than it was, not less. The
system was built so this decision could be made honestly: every VM reads
`NotScanned` today, no claim needs walking back, and no user was ever misled.

### 2026-07-17 (late) — Phase 6 pass 2a: the revert, built and verified

Decision 18 decided targeted-on-cause; this pass **removes the proactive
machinery** so the decision is true in the code, not just on paper. Pure
subtraction — the scan stage, the result-gate, the fleet-wide enrolment filter
(D15), the `csam-report` chain, and the `LazysyncState.CsamScan` record all come
out; `RF > 0` returns to the enrolment predicate; lazysync is once again only
about replication. What deliberately stays: the `ICsamScanner` seam + honest
`NullCsamScanner` + their DI registration (unused between 2a and 2b — a seam
waiting for its caller), and the single-exit `finally` merge-back (a real
pre-existing bug fix, unrelated to CSAM). Applied from `PASS2A_EDITS.md`; tested
per `PASS2A_TEST_RUNBOOK.md` with two rewritten scripts (`test-compliance-hold.sh`,
`test-lazysync-regression.sh`).

**Verified by regression, not by feature — "lazysync behaves exactly as it did
before pass 1."** Nine of ten doors green; one untested for a stated reason; none
failed.

- **RF>0 still replicates (the load-bearing check).** Proven by artefact, not by
  the test's live window. `48b30a77`'s `lazysync.json` was captured pre-deploy
  carrying pass-1's `csamScan`; post-deploy the same file reads `version: 55`,
  `lastSyncAt` today, no `csamScan`. In the 2a build the *only* remaining writer
  of that file is `LazysyncDaemon.SaveStateAsync`, downstream of `Version++` /
  `RegisterManifestAsync` / block push (the scan-stage saves were removed with the
  stage). So the rewrite is proof a full push cycle completed — the VM was merely
  idle during the test's own window, which is why the regression script fell to
  its no-push branch there.
- **RF=0 no longer enrolled** (the headline of the revert): a Running RF=0 VM gets
  no snapshot line, in a cycle that demonstrably ran. **Idle-VM merge-back still
  holds** (no orphan overlays). **System/container VMs untouched.**
- **Old `lazysync.json` with `csamScan` still loads, no shim** — and this is
  *non-vacuous* only because the pre-deploy capture proved the field was present
  (with `outcome: 2`, an int-valued enum, the member most likely to break
  deserialisation). Confirms `JsonOptions.Wire` leaves `UnmappedMemberHandling`
  unset → `Skip`. **Closes the VERIFY that pass 2's plan flagged.**
- **`POST /api/compliance/csam-report` → 404** (the controller is deleted, not
  merely unreachable). Delete/start-while-held still refused with `VM_HELD`; the
  hold is an audited human admin action; the audit records each run's pair.
- **No new build warnings** where the scanner was. (`-warnaserror` fails on this
  repo — 18 pre-existing warnings across 8 unrelated files — so the real check is
  "nothing new in 2a's diff," which holds. The one CA1416 in `LazysyncDaemon.cs`
  is pre-existing `File.SetUnixFileMode`, shifted a few lines by the revert, and
  only fires when building on Windows.)

**One door untested, deliberately: "no local BlockStore VM ⇒ no cycle at all, and
no VM frozen."** This is the single behaviour change in the diff (pass 1 removed
the top-of-cycle blockstore skip so the scan wouldn't ride a storage dependency;
2a restores it). Every node currently runs a local BlockStore VM, so the skip
can't be reached without stopping one — and `SystemVmReconciler` redeploys a
stopped BlockStore VM underneath the test. Fighting the reconciler from a script
would give a result not worth trusting. **Left open with its reason** — it closes
for free the day a BlockStore-less node exists, or in a disposable environment
where the reconciler can be paused. An honest gap beats a rigged pass. The risk it
guards: under pass 1, such a node froze and snapshotted every tenant VM for a push
that could not happen.

**Two findings worth carrying forward.** (1) On first application the orchestrator
half was skipped — `CsamReportController.cs` was still on disk, so the controller
stayed registered and answered `403`, not `404`. The 403-vs-404 distinction in the
test is what caught it (auth ran ⇒ route matched ⇒ still registered). *Anyone
rebuilding from `PASS2A_EDITS.md` must confirm the file is actually gone, not
assume the edit applied.* (2) Two test bugs were mine and are recorded rather than
hidden: a start-while-held probe sent `{"action":"Start"}` when `VmAction` binds
as an enum (fails model validation *before* the hold check — a false failure;
fixed to send the integer and to assert `VM_HELD` specifically, not a bare 400),
and a couple of grounding probes assumed a response shape before reading it
(`.status` vs `.data.vm.status`). Same root cause both times — asserting a shape
unread — and the reason the `ApiResponse<T>` envelope is now checked explicitly.

**Two questions closed.** The historical overlay-leak question (was the pre-fix
`changedChunks==0` leak ever live?) is **unanswerable** — it can only be seen on a
*pre-pass-1* node, and pass 1 reached the whole fleet before anyone looked; the
current clean overlay state confirms the *fix* works, not whether the old bug bit.
And `JsonOptions.Wire` / `UnmappedMemberHandling`, above.

**Closed (2026-07-18):** the `blockstoreAddr == null` early return in `RunCycleAsync`
(edit 1f) was verified against git history. `git log -S "blockstoreAddr == null"`
shows the guard entered the file in its first commit (`f49a654`, 2026-03-28) and
never left — present continuously through pass 1 and into `517f712` (the pre-2a
working tree). The 2a version is structurally identical to the original:
top-of-cycle, before VM enumeration, `LogDebug`, `return`. The sole difference is
one word of log text (2a dropped "running" from "no local BlockStore VM running");
cosmetic, no behavioural effect. History also settles a related assumption: the
`RF>0` + `!ComplianceHold` enrolment filter **predates pass 1** (added `de1ff6a`,
"stop replicating a held VM explicitly"), so pass 1 never removed it and 2a's revert
touched only the scan stage — a cleaner revert than the plan feared.
**2a now has no open items.**

**D1 (the `RF=0` dirty bitmap) is now dead, not deferred** — it answered "what
changed since the last cycle?", and there are no cycles. The external claim is
unchanged and now structurally enforced: every VM reads `NotScanned`; *"reactive
detection + template-publish review."*

**Verification detail (door-by-door — folds in the former `PASS2A_BUILDLOG.md`).**
Ten doors from `PASS2A_EDITS.md` §6; scripts `test-compliance-hold.sh` (7/7) and
`test-lazysync-regression.sh` (4/4):

| # | Door | How it closed |
|---|---|---|
| 1 | RF>0 enrolled | regression check A green (snapshot line = enrolment). A's "idle, no push" message does **not** prove replication — door 2 does. |
| 2 | RF>0 replication unchanged | **by artefact:** `48b30a77`'s `lazysync.json` went from `csamScan` present (pre-deploy) to `version:55, lastSyncAt` today, no `csamScan` — and the only remaining writer of that file (`LazysyncDaemon.cs:378`) sits downstream of `Version++`/manifest/push, so the rewrite proves a full cycle ran. |
| 3 | idle-VM merge-back | check E green — no `lazysync-overlay-*.qcow2` persists. The one pass-1 fix 2a keeps. |
| 4 | no BlockStore ⇒ no cycle | **untested** — see below. |
| 5 | system/containers not enrolled | `journalctl \| grep "snapshot taken"` over 15 min → only `48b30a77` (General, RF=1, not container). |
| 6 | old `lazysync.json` loads, no shim | check F green, **non-vacuous** — the pre-deploy capture proved `csamScan` (with int-enum `outcome:2`) was present; it loaded clean, no "corrupt state" warning. Confirms `UnmappedMemberHandling` unset → `Skip`. VERIFY 8.1 closed. |
| 7 | `csam-report` gone | `→ 404`. **First run returned 403** — the controller deletion had been skipped, `CsamReportController.cs` still on disk; deleted + redeployed → 404. The 403-vs-404 check caught it. |
| 8 | seam registered + unused | `Program.cs:351` `AddSingleton<ICsamScanner,NullCsamScanner>` present; only other source hit is `NullCsamScanner.cs` itself. No ctor/field/resolve. |
| 9 | hold is human-admin, delete/start-while-held refused | checks 2–6 green: suspend 200; DELETE-held → `VM_HELD`; start-held → `VM_HELD`; resume 200; audit pair present. |
| 10 | no new build warnings | all six projects compiled; nothing new at the former scanner sites. (`-warnaserror` fails repo-wide on 18 pre-existing warnings, so the check is "nothing new in the diff"; the lone CA1416 is pre-existing `File.SetUnixFileMode`, Windows-only.) |

Door 4 stays untested because every node runs a local BlockStore VM and
`SystemVmReconciler` redeploys a stopped one underneath the test — fighting the
reconciler yields a result not worth trusting; it closes for free on a
BlockStore-less node. **Kept unchanged on purpose:** the `ICsamScanner` seam +
`NullCsamScanner` + DI registration; the single-exit `finally`; delete-while-held
at the service boundary; hold/heartbeat and all ToS/declaration/role-case work.
**Scripts renamed with the pass:** `test-csam-pass1.sh` → `test-compliance-hold.sh`
(a property that outlives the pass, and one 2b's guard depends on);
`test-csam-node.sh` → `test-lazysync-regression.sh` (16 checks → 4; the
"observe the per-cycle scan" premise no longer exists).

### 2026-07-18 — Phase 6 pass 2b: the targeted scan chain, built and verified with the stub

Pass 2a removed the proactive machinery; 2b builds the thing Decision 18 actually
wants — *report → hold + preserve → targeted hash check → human decision*. Additive;
nothing removed. The whole chain is proven end to end **with `NullCsamScanner`
reporting `NotScanned`**, exactly as pass 1 was de-risked: 2c fills a socket rather
than designs one. Applied from `PASS2B_EDITS.md`; tested by `test-scan-chain.sh`
(orchestrator, 10/10), `test-scan-node.sh` (node, 3/3 + 1 correct skip), and a
documented Failed-branch procedure.

**The chain, and the receipt.** An admin holds a VM under a report reference
(`suspend-vm {vmId, reason, reference}`), then orders `scan-vm {vmId, reference,
reason}`; the command rides the existing push/poll loop; the node verifies the VM
is not running, runs the scanner, and returns the result on the ack's `data`
channel; the orchestrator lands it on the named report. A real run left this record
on `ABU-2026-00045`, and it is the proof the whole path works:

> `status: Completed, outcome: NotScanned, matcher: NullCsamScanner`, ordered
> 07:52:19 → completed 07:52:39 (a 20-second round trip). `completedAt` cannot
> exist unless the node ran the handler and the ack routed back to *this* report;
> `NotScanned` proves the honesty clamp held; `NullCsamScanner` is the scanner
> naming *itself* (2c's real matcher will name itself here with no handler change).

**The guard is the design, and it fails closed on every axis** (refusal matrix, all
green): no reference → refused; reference that doesn't resolve → refused; VM not
held → `NOT_HELD`; VM held but under a *different* reference → `REFERENCE_MISMATCH`.
The precondition and the "on cause" gate are the same fact — a scan happens only
against a VM formally held under the very report it answers. `VirtualMachine` gained
`ComplianceHoldReference` (current-state, distinct from the append-only audit row);
`SetVmComplianceHoldAsync` sets and clears it with the hold; the guard is a field
read, never a replay of the 200-capped audit log.

**Two design wins carried from the (a)–(d) round, both grounded before coding.**
(b) A *failed* scan lands as `status: Failed` with the node's reason, not silence —
the ack is routed to the report **before** the VM-status machine, because a held VM
is `Stopped`, matches no status branch, and a failure would otherwise return `true`
and vanish (the exact "discarded freshness verdict" shape from the §7 signing-path
audit, caught before it shipped). (d) The result rides the existing ack `data`
channel (as `AllocatePort` does) — **no node-initiated endpoint, no new auth
surface.** And the scan record is a *list*: a re-scan appends, never overwrites, so
clicking twice cannot erase evidence.

**A gap found while writing the tests, and closed (§16 of the edits).** The guard
requires `ComplianceHoldReference` to match, but as first written *nothing
admin-reachable set it* — `suspend-vm` had no reference field, so a VM held through
the endpoint recorded null and every scan returned `REFERENCE_MISMATCH`: guard
correct, feature unreachable. Fixed by giving `suspend-vm` an optional `reference`
(additive; omitting it records null → that VM simply can't be scanned until re-held
with one). The refusal matrix passed *before* this; the happy path became reachable
*after* it — which is exactly what the test showed, red then green.

**Two test bugs were mine and are recorded rather than hidden.** A missing-reference
check asserted on the controller's `REFERENCE_REQUIRED`, but a non-nullable
`ScanVmRequest.Reference` fails at model binding *first* (same string-vs-enum shape
as pass 2a's Start-while-held probe — I made the same class of mistake twice);
fixed to test the empty-string case that reaches the guard, plus a separate
omitted-key case, each accepting its correct fail-closed refusal. And a `curl` that
returned `000` (no response — a transient orchestrator blip mid-run) displayed the
*previous* request's body, making a network failure read as a logic response; fixed
to clear the body file per request and abort loudly on `000`. Root cause both
times: asserting a shape or state without reading what the system actually returns.

**The Failed branch is closed as verified-by-construction (accepted 2026-07-18).**
Forcing "running AND held" is deliberately hard — the hold force-stops the VM and
start-while-held is refused, which is correct behaviour, not a test gap. The node's
running-VM refusal resolves through the *exact same* `NodeService` ack-routing as
the observed Completed path: same report lookup by `commandId`, same
`CompleteScanAsync` call, differing only in the status enum (`Failed` vs
`Completed`) and the error string. Since the `if (ack.Success)` branch is observed
working (the `ABU-2026-00045` record), its `else` is one enum value away, sharing
the mechanism rather than adding one. **Decision: accept by construction rather than
force a flaky race for a green tick** — chasing the race would be effort that does
not earn its cost, and its unique addition over the observed path is merely that one
error string reads "running." `test-scan-failed-path.sh` remains in the tree for any
environment that later wants to observe it directly (or the deterministic
missing-disk variant, which exercises the same routing without needing a running
VM), but it is not a prerequisite for considering 2b complete.

**Enums appended, never renumbered:** `NodeCommandType.ScanVm = 10` (the dispatched
0–9 block, not the 100+ node-local block), `EnforcementActionType.ScanVm = 7`. Every
scan order writes an audited `EnforcementAction` with the reference and commandId —
a scan is an admin-only, reason-required, reference-bound compliance action, the
same *kind* as everything else on that surface.

**Still honest, still `NotScanned`.** With the matcher unwired every outcome is
`NotScanned`; the UI renders it as "not checked", never a green tick or "clean";
the external claim is unchanged. 2b built the socket; 2c (below, still gated) fills
it.

### Open follow-up (deliberate, not a regression to fix blindly)

**Three ToS/declaration paths verified only by reasoning (2026-07-16).** Not
defects — conditions we could not create. (a) The CLI/agent `region` default
alignment (`'unknown'` → `'default'`): the test node has an explicit region, so
the path the fix protects — a node with no `region` in `settings.json` — is
untested. Try it on the next fresh node. (b) The stale-ToS refusal: needs a
version bump. It will exercise itself the day counsel's text lands and every
acceptance invalidates at once — force it on staging first, not in production on
a busy day. (c) Machine binding isolated from the country check: `test-tos-gates.sh`
§5c pairs them so a missing binding still fails safe, which means it cannot prove
the machine clause alone. Staging only, per the script's checklist item F.

**Crashed-VM auto-recovery.** With the watchdog no longer starting Stopped VMs, a tenant VM that crashes on a *healthy* node stays Stopped/Error until the owner restarts it. The orchestrator follows node-reported state and only redeploys VMs whose node is *offline* (the migration scan) — there is no "should be Running but is Stopped on a healthy node → StartVm" loop today. If auto-recovery is wanted, it belongs in orchestrator reconciliation and needs an explicit desired/intended run-state to distinguish a crash from an owner stop (the same distinction the node deliberately refuses to guess). Decide before launch; do not restore the indiscriminate node-side restart.

**~~Clearing a node-side match after human dismissal.~~ DISSOLVED by Decision 18 (2026-07-17).** The problem was that a `Match` persisted in `lazysync.json` blocked replication forever, even after a human dismissed the report — a false-positive trap with no recovery path. Under targeted scanning there is no per-cycle scan, no `lazysync.json` scan record, and no replication gate: a scan result is evidence attached to **one abuse report**, and dismissing that report is already the whole recovery path. *Worth noting the shape: this was a real problem created entirely by the proactive design, and it disappeared with the design rather than needing a mechanism of its own. That is usually the sign a design was carrying weight it did not need.* False positives remain real (perceptual hashes collide) — they now land where a human is already looking, which is where they belong.

**Replica quarantine on hold (Phase 6, Decision 14).** Holding a VM halts new replication but does not walk back blocks already in the block-store/DHT. The quarantine — stop announcing/serving, retain under seal for evidence — is unbuilt and tracked as Phase 6 step 3a.

**Template versioning (Phase 3 enhancement) — ✅ built (2026-06-28).** Keeping the approved version live while a draft revision is reviewed separately is now built (draft-revision model; see the 2026-06-28 build-log entry). Superseded slice 1b.

**Private community templates route to review.** Slice 1's publish gate keys on `IsCommunity`, not visibility, so a Private (author-only, never amplified) community template also lands in the review queue. If undesired, that's a one-line refinement (`IsCommunity && Visibility == Public → PendingReview`).

**Abuse queue — deliberate omissions (Phase 4).** "warn" records a decision but does not notify the reported party — there is no notification mechanism to reuse, and one wasn't invented; wire it if/when a notification system exists. Takedown suspends the target *wallet* (`SuspendAsync`); a VM-scoped variant (`SuspendVmAsync`) is a small addition if reports commonly target a single VM. A wallet with no account falls through to the denylist **block** (the compliance surface), not duplicated in the abuse controller. Runs of `test-abuse.sh` seed reports that stay `Open` — smoke-test noise to dismiss, not real reports.
