using Orchestrator.Persistence;
using Orchestrator.Models;
using System.Text.Json;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Interfaces;
using DeCloud.Shared.Enums;

namespace Orchestrator.Services;

/// <summary>
/// Background service that checks node health periodically
/// </summary>
public class NodeHealthMonitorService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<NodeHealthMonitorService> _logger;
    private readonly TimeSpan _checkInterval = TimeSpan.FromSeconds(30);

    public NodeHealthMonitorService(
        IServiceProvider serviceProvider,
        ILogger<NodeHealthMonitorService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Node Health Monitor started");

        // Startup grace: after an orchestrator restart, node.LastSeenAt reflects
        // heartbeats received by the PREVIOUS process — stale by however long
        // the orchestrator itself was down, not the node. Without this delay,
        // every deploy marks every node offline (observed 2026-07-14 21:08:52:
        // both nodes, "no heartbeat for 2.1/2.3 minutes" during a ~2-min
        // rebuild), emitting false NodeOffline events and recording false
        // reputation downtime against nodes that never blinked. Two minutes of
        // silence lets real heartbeats refresh LastSeenAt first. Genuinely-dead
        // nodes are still caught — detection just starts 2 minutes later,
        // matching TenantVmReconciler's and VmSchedulerService's startup delays.
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var nodeService = scope.ServiceProvider.GetRequiredService<INodeService>();
                
                await nodeService.CheckNodeHealthAsync();
                await scope.ServiceProvider.GetRequiredService<OutageNotices>().CheckAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking node health");
            }

            await Task.Delay(_checkInterval, stoppingToken);
        }
    }
}

/// <summary>
/// Scans for VMs stranded on offline nodes and triggers migration to a healthy node.
///
/// Runs every 10 seconds (existing _scheduleInterval). New-VM scheduling (which
/// needs plain-text passwords) remains commented out below.
/// </summary>
public class VmSchedulerService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<VmSchedulerService> _logger;
    private readonly TimeSpan _scheduleInterval = TimeSpan.FromSeconds(10);

    public VmSchedulerService(
        IServiceProvider serviceProvider,
        ILogger<VmSchedulerService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("VmSchedulerService started (migration scan active)");

        // 2-minute startup delay — let NodeHealthMonitor mark offline nodes first.
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                await ScanMigratingVmsAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "VmSchedulerService scan failed");
            }

            await Task.Delay(_scheduleInterval, stoppingToken);
        }

        _logger.LogInformation("VmSchedulerService stopped");

        // ── Original new-VM scheduler (needs plain-text passwords — cannot run here) ──
        /*
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var vmService = scope.ServiceProvider.GetRequiredService<IVmService>();
                await vmService.SchedulePendingVmsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error scheduling VMs");
            }
            await Task.Delay(_scheduleInterval, stoppingToken);
        }
        */
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Migration scan
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Finds VMs in Error + {Migrating | Recovering} with no command in flight
    /// and issues a CreateVm command to the best available target node.
    /// </summary>
    private async Task ScanMigratingVmsAsync(IServiceProvider services, CancellationToken ct)
    {
        var dataStore = services.GetRequiredService<DataStore>();
        var blockStoreService = services.GetRequiredService<IBlockStoreService>();
        var schedulingService = services.GetRequiredService<IVmSchedulingService>();
        var rebuilder = services.GetRequiredService<VmRebuilder>();
        var confirmations = services.GetRequiredService<CopyConfirmations>();

        // Query MongoDB directly — the in-memory ActiveVMs dict may not reflect
        // LazysyncStatus updates written by MarkNodeVmsAsErrorAsync, which fetches
        // and saves VMs via MongoDB bypassing the in-memory write path.
        var allVms = await dataStore.GetAllVMsAsync();

        // Gate migration on node-offline status rather than LazysyncStatus.
        // LazysyncStatus is informational and prone to billing-race overwrites.
        // The correct semantic: migrate Error VMs whose host node is confirmed offline.
        // MigrateVmAsync checks manifest state downstream and marks Unrecoverable if
        // no confirmed replica exists.
        // Nodes whose VMs must be evacuated: offline (disaster recovery) and
        // compliance-suspended (operator blocked — drain replicated VMs to clean
        // nodes). The same migration pipeline serves both; only the trigger differs.
        var allNodesForScan = await dataStore.GetAllNodesAsync();
        // Migration is the one action here whose cost is asymmetric: it commits an
        // authority transfer and (by zombie rules) the destruction of the source
        // copy on reconnect. Cheap reversible actions (mark-Error, ingress, billing
        // pause) stay on the 2-minute signal; migration alone waits out the window
        // in which sleeping-laptop nodes routinely reappear. Measured from
        // LastSeenAt, so it includes the 2-minute detection time. Suspended nodes
        // are exempt — they are online; their drain is deliberate, not a guess.
        var migrationGraceWindow = TimeSpan.FromMinutes(5);   // tunable
        var scanNow = DateTime.UtcNow;
        var evacuateNodeIds = allNodesForScan
            .Where(n => n.Status == NodeStatus.Suspended ||
                        (n.Status == NodeStatus.Offline &&
                         scanNow - n.LastSeenAt > migrationGraceWindow))
            .Select(n => n.Id)
            .ToHashSet();
        var suspendedNodeIds = allNodesForScan
            .Where(n => n.Status == NodeStatus.Suspended)
            .Select(n => n.Id)
            .ToHashSet();

        var candidates = allVms
            .Where(v =>
                v.Status == VmStatus.Error &&
                // A compliance-held VM must never be auto-revived on another node.
                // Migration re-creates AND starts the VM on the target, and the hold is
                // node-local persisted state that does not travel in CreateVmPayload — so a
                // migrated held VM would come up running. Held VMs stay out of the pipeline;
                // their data is already replicated, and normal scheduling re-places them once
                // an admin lifts the hold.
                !v.ComplianceHold &&
                v.Spec.ReplicationFactor > 0 &&
                !string.IsNullOrEmpty(v.NodeId) &&
                // Evacuated node, or the VM's own (online) node said it no longer has
                // the VM (StartVm answered NOT_FOUND) — then there is nothing to wait for.
                (evacuateNodeIds.Contains(v.NodeId) || v.NodeReportedMissingAt != null) &&
                string.IsNullOrEmpty(v.ActiveCommandId) &&
                // Unrecoverable is a terminal, deliberate classification (no confirmed
                // replica), written only by ClassifyOfflineVm and MigrateVmAsync — never
                // on the volatile manifest-push/audit path. Excluding it here is safe
                // (unlike the other LazysyncStatus values) and makes the existing
                // "exits the filter permanently" contract in MigrateVmAsync actually true.
                v.LazysyncStatus != LazysyncStatus.Unrecoverable)
            .ToList();

        if (candidates.Count == 0) return;

        _logger.LogInformation(
            "VmSchedulerService: {Count} VM(s) pending migration", candidates.Count);

        // The disk holds programs for one kind of processor, so only nodes with the same will do.
        var partners = services.GetRequiredService<VmPartners>();
        var specs = candidates.ToDictionary(vm => vm.Id, vm =>
        {
            var spec = vm.Spec.Copy();
            spec.Constraints = [.. vm.Spec.Constraints ?? [], new Constraint
            {
                Target = ConstraintTargets.Node.Cpu.Architecture,
                Operator = ConstraintOperators.Eq,
                Value = allNodesForScan.FirstOrDefault(n => n.Id == vm.NodeId)?.Architecture ?? "x86_64"
            }];
            return spec;
        });

        foreach (var vm in candidates)
        {
            if (ct.IsCancellationRequested) break;

            try
            {
                // Never from an older copy than the nodes have. A suspended node still
                // reports, so for its VMs any report since the start will do.
                var host = allNodesForScan.FirstOrDefault(n => n.Id == vm.NodeId);
                var lastHeard = vm.NodeReportedMissingAt ?? (host?.Status == NodeStatus.Offline ? host.LastSeenAt : null);
                if (!await confirmations.KnowsNewestAsync(vm, lastHeard))
                {
                    _logger.LogInformation(
                        "VM {VmId}: waiting for a node with a copy to say which version is the newest", vm.Id);
                    const string waiting =
                        "No node with a copy of this VM is reachable. It will be rebuilt as soon as one is.";
                    if (confirmations.NodesHadTimeToReport(lastHeard) &&
                        await dataStore.GetVmAsync(vm.Id) is { } lost && lost.StatusMessage != waiting)
                    {
                        lost.PushMessage(waiting, VmMessageLevel.Warning, "scheduler");
                        lost.UpdatedAt = DateTime.UtcNow;
                        await dataStore.SaveVmAsync(lost);
                    }
                    continue;
                }
                await MigrateVmAsync(vm, specs, partners, dataStore, blockStoreService, schedulingService, rebuilder, ct);
                // Once it has its new node, those that belong with it have to go there too.
                if (await dataStore.GetVmAsync(vm.Id) is not { Status: VmStatus.Error }) specs.Remove(vm.Id);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Migration failed for VM {VmId}", vm.Id);
            }
        }

        // ── Compliance drain ─────────────────────────────────────────────────
        // Suspended-operator nodes: evacuate their replicated tenant VMs to clean
        // nodes via the migration pipeline above. These VMs are still Running on the
        // (online) suspended node; transition them to Error so the next scan migrates
        // each from its last confirmed replica. Only VMs that already hold a confirmed
        // replica (Protected/Replicating) are drained — unconfirmed ones are left to
        // finish seeding on the still-alive source and picked up on a later cycle.
        // Ephemeral (factor 0) VMs are not drainable: they stay running and resolve to
        // Lost at hard cutoff (slice 3). Held VMs are already Stopped, so the Running
        // filter skips them.
        if (suspendedNodeIds.Count > 0)
        {
            var drainCandidates = allVms
                .Where(v =>
                    v.Status == VmStatus.Running &&
                    v.Role == VmRole.General &&
                    v.Spec.ReplicationFactor > 0 &&
                    !v.ComplianceHold &&
                    !string.IsNullOrEmpty(v.NodeId) &&
                    suspendedNodeIds.Contains(v.NodeId) &&
                    string.IsNullOrEmpty(v.ActiveCommandId) &&
                    (v.LazysyncStatus == LazysyncStatus.Protected ||
                     v.LazysyncStatus == LazysyncStatus.Replicating))
                .ToList();

            if (drainCandidates.Count > 0)
            {
                _logger.LogInformation(
                    "VmSchedulerService: draining {Count} replicated VM(s) off suspended node(s)",
                    drainCandidates.Count);

                var drainLifecycle = services.GetRequiredService<IVmLifecycleManager>();

                foreach (var vm in drainCandidates)
                {
                    if (ct.IsCancellationRequested) break;

                    try
                    {
                        vm.PushMessage(
                            "Operator suspended — migrating to another node.",
                            VmMessageLevel.Warning, "compliance");

                        await drainLifecycle.TransitionAsync(
                            vm.Id,
                            VmStatus.Error,
                            TransitionContext.Compliance("operator suspended — draining node"));
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "Failed to transition VM {VmId} to Error for compliance drain", vm.Id);
                    }
                }
            }
        }

        // ── Compliance hard cutoff (operator-node takedown, slice 3) ──────────
        // A suspended node is cut off once it has nothing left to drain: no
        // confirmed-replica VM still on it, nothing in the migration pipeline for it,
        // and no in-flight migration sourced from it. What remains then is ephemeral
        // (→ Lost) and replicas that never confirmed (→ Unrecoverable) — neither leaves
        // via migration. CutoffSuspendedNodeAsync re-checks the manifest before the
        // irreversible deregister, so a stale LazysyncStatus cannot cause premature
        // cutoff. Unconfirmed replicas do not block cutoff (lost here, as in a crash).
        if (suspendedNodeIds.Count > 0)
        {
            var nodeService = services.GetRequiredService<INodeService>();
            foreach (var nodeId in suspendedNodeIds)
            {
                if (ct.IsCancellationRequested) break;

                var stillDraining = allVms.Any(v =>
                    v.Role == VmRole.General &&
                    v.Spec.ReplicationFactor > 0 &&
                    !v.ComplianceHold &&
                    v.LazysyncStatus != LazysyncStatus.Unrecoverable &&
                    (
                        (v.NodeId == nodeId && v.Status == VmStatus.Running &&
                            (v.LazysyncStatus == LazysyncStatus.Protected ||
                             v.LazysyncStatus == LazysyncStatus.Replicating)) ||
                        (v.NodeId == nodeId && (v.Status == VmStatus.Error ||
                                                v.Status == VmStatus.Provisioning)) ||
                        (v.MigrationSourceNodeId == nodeId &&
                            !string.IsNullOrEmpty(v.ActiveCommandId))
                    ));

                if (stillDraining) continue;

                try
                {
                    await nodeService.CutoffSuspendedNodeAsync(nodeId, "operator blocked", ct);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Compliance hard cutoff failed for node {NodeId}", nodeId);
                }
            }
        }
    }

    private async Task MigrateVmAsync(
        VirtualMachine vm,
        IReadOnlyDictionary<string, VmSpec> specs,
        VmPartners partners,
        DataStore dataStore,
        IBlockStoreService blockStoreService,
        IVmSchedulingService schedulingService,
        VmRebuilder rebuilder,
        CancellationToken ct)
    {
        // ── Step 1: Get manifest from blockstore ─────────────────────────────
        var manifest = await blockStoreService.GetMigrationManifestAsync(vm.Id, ct);
        if (manifest == null)
        {
            _logger.LogWarning("VM {VmId}: no confirmed replica — marking Unrecoverable", vm.Id);
            var unrecoverable = await dataStore.GetVmAsync(vm.Id);
            if (unrecoverable != null)
            {
                unrecoverable.LazysyncStatus = LazysyncStatus.Unrecoverable; // ← exits the filter permanently
                unrecoverable.PushMessage(
                    "No confirmed replica exists — VM cannot be migrated automatically. " +
                    "Redeployment from scratch required.",
                    VmMessageLevel.Error, "scheduler");
                unrecoverable.UpdatedAt = DateTime.UtcNow;
                await dataStore.SaveVmAsync(unrecoverable);
            }
            return;
        }

        // ── Step 2: Select target node ───────────────────────────────────────
        // Region/zone constraints are already in vm.Spec.Constraints (lowered
        // at VM creation); specs adds the architecture. If the VM's solutions tie
        // it to others, all of those that need a new node are placed together.
        PartnerRule? rule;
        Node? targetNode;
        var withExtraTerms = 0;
        try
        {
            (rule, targetNode) = await partners.PlaceLostAsync(vm, specs, ct);
            if (rule == null)
                targetNode = await schedulingService.SelectBestNodeForVmAsync(specs[vm.Id], ct);
            if (targetNode == null)
                withExtraTerms = (await schedulingService.GetScoredNodesForVmAsync(specs[vm.Id], ct))
                    .Count(scored => scored.TermsToAccept != null);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "VM {VmId}: scheduling service failed during migration", vm.Id);
            return;
        }

        if (targetNode == null)
        {
            _logger.LogWarning("VM {VmId}: no eligible migration target", vm.Id);

            var strandedVm = await dataStore.GetVmAsync(vm.Id);
            if (strandedVm != null)
            {
                // Derive a region hint from the locality constraint if one is set,
                // so the status message remains informative without reading flat fields.
                var regionConstraint = vm.Spec.Constraints?
                    .FirstOrDefault(c => c.Target == ConstraintTargets.Node.Locality.Region
                    && c.Operator == ConstraintOperators.Eq);
                var regionHint = regionConstraint != null
                    ? $" in region '{regionConstraint.Value}'"
                    : "";
                var hasConstraints = vm.Spec.Constraints is { Count: > 0 };

                var newMessage =
                    $"Waiting for an available node{regionHint}. " +
                    "Migration will proceed automatically when one becomes available" +
                    (withExtraTerms > 0
                        ? $". {withExtraTerms} {(withExtraTerms == 1 ? "node has" : "nodes have")} room but also extra terms: accept them on this VM's page to have it rebuilt there."
                        : rule != null
                            ? $". The rules of its solution {rule.Solution} have to hold there too ({rule.Rule}): remove them if it should start without the others."
                        : hasConstraints
                            ? ", or update your scheduling constraints to broaden eligibility."
                            : ".");

                if (strandedVm.StatusMessage != newMessage)
                {
                    strandedVm.PushMessage(newMessage, VmMessageLevel.Warning, "scheduler");
                    strandedVm.UpdatedAt = DateTime.UtcNow;
                    await dataStore.SaveVmAsync(strandedVm);
                }
            }
            return;
        }

        // ── Step 2.5: Pre-flight DHT check (Phase D) ─────────────────────────
        // The blockstore mesh handles ongoing repair (Phase B + C), but the
        // orchestrator's audit now runs on a 6-hour sentinel cadence for steady-
        // state manifests. By migration time, the ConfirmedChunkMap snapshot
        // could be up to 6h stale — some CIDs we expect to fetch might have
        // lost all providers without the orchestrator noticing. A one-shot DHT
        // walk before authority transfer catches this and defers the migration
        // cleanly rather than committing to a partial reconstruction on the target.
        //
        // Uses the TARGET's DHT VM (the source is offline by definition). The
        // target's DHT walk is also the most accurate predictor of what its
        // blockstore will see when fetching via bitswap.
        var preflightOk = await MigrationPreflightAsync(
            targetNode, manifest.ChunkMap, vm.Id, ct);
        if (!preflightOk)
        {
            _logger.LogWarning(
                "VM {VmId}: pre-flight DHT check failed — too many ChunkMap CIDs " +
                "have no remote providers. Deferring migration to next scan cycle.",
                vm.Id);
            var deferred = await dataStore.GetVmAsync(vm.Id);
            if (deferred != null)
            {
                deferred.PushMessage(
                    "Too many parts of this VM's copy can't be reached right now. " +
                    "Rebuilding it is tried again shortly.",
                    VmMessageLevel.Warning, "scheduler");
                deferred.UpdatedAt = DateTime.UtcNow;
                await dataStore.SaveVmAsync(deferred);
            }
            return;
        }

        var migrationStatus = manifest.ConfirmedVersion == manifest.CurrentVersion
            ? "Ready"
            : "ReadyWithDataLoss";

        // ── Re-fetch + idempotency gate ──────────────────────────────────────
        // Another scan cycle or concurrent process may have already acted on this VM.
        var fresh = await dataStore.GetVmAsync(vm.Id);
        if (fresh == null ||
            fresh.ActiveCommandId != null ||
            fresh.Status != VmStatus.Error)
        {
            _logger.LogDebug("VM {VmId}: state changed since scan — skipping", vm.Id);
            return;
        }

        // ── Hold the room on the target ──────────────────────────────────────
        // Several VMs of a lost node move in the same scan; each must see the
        // room the ones before it took. Checked again here because the pre-flight
        // above takes time.
        var (reservedNode, rejection) = await schedulingService.ReserveNodeForVmAsync(
            fresh.Spec, targetNode.Id, ct: ct);
        if (reservedNode == null)
        {
            _logger.LogInformation(
                "VM {VmId}: node {TargetNode} can no longer take it — retrying next cycle ({Reason})",
                vm.Id, targetNode.Id, rejection);
            return;
        }

        _logger.LogInformation(
            "VM {VmId} ({LazysyncStatus}): {SourceNode} → {TargetNode} " +
            "confirmedV={CV} ({MigrationStatus})",
            fresh.Id, fresh.LazysyncStatus,
            fresh.NodeId ?? "none", targetNode.Id,
            manifest.ConfirmedVersion, migrationStatus);

        fresh.Move = null; // whatever move was under way, its source is gone
        await rebuilder.BuildAsync(
            fresh, targetNode, manifest.ConfirmedRootCid, manifest.ChunkMap,
            $"Migrating to node {targetNode.Id} (confirmedV={manifest.ConfirmedVersion}, {migrationStatus}).");
    }

    /// <summary>
    /// Pre-flight DHT walk against the migration target. Samples 50 random CIDs
    /// from the ChunkMap and verifies the target's DHT VM can FindProviders for
    /// each. At a 90% pass threshold, the false-positive rate (deferring a
    /// healthy manifest) is negligible; the false-negative rate (allowing a
    /// degraded manifest through) is bounded by what bitswap retry can absorb
    /// during target-side reconstruction.
    ///
    /// Step 1 (added 2026-05-31): Before the DHT walk, ask the target's
    /// blockstore directly which CIDs it already holds for this VM. Phase B/C
    /// mesh replication writes /owners/{vmId} on every receiver, so this is the
    /// authoritative source for "does the target have the blocks." If the
    /// target already holds the ChunkMap CIDs locally, no DHT lookup is needed
    /// — bitswap reconstruction on the target is a local read. This path is
    /// essential when the mesh collapses to two nodes and the source dies: the
    /// surviving target's DHT routing table empties (Finding 1 then returns
    /// HTTP 503 on /providers), and the DHT walk would defer the migration
    /// indefinitely even though the target holds every required block.
    ///
    /// Returns true (allow) if the target has no DHT VM at all — we'd rather
    /// migrate optimistically than block on missing infrastructure metadata.
    /// Returns false (defer) if every sampled CID returns indeterminate — we
    /// can't validate at all, so committing to authority transfer is unsafe.
    /// </summary>
    private async Task<bool> MigrationPreflightAsync(
        Node targetNode,
        Dictionary<long, string> chunkMap,
        string vmId,
        CancellationToken ct)
    {
        const int SampleSize = 50;
        const double MinPassRate = 0.90;

        var allCids = chunkMap.Values
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct()
            .ToList();

        if (allCids.Count == 0)
        {
            return true; // empty manifest — let downstream handle it
        }

        // ── Step 1: Direct blockstore inventory check ──────────────────────────
        // Authoritative ground truth: the target's blockstore knows what it has.
        // Short-circuits the DHT walk in cases where the DHT view is degraded
        // but Phase B/C replication has already placed the blocks on the target.
        // A sample, as below: the whole list of a big disk takes too long over a slow line.
        var cids = allCids
            .OrderBy(_ => Random.Shared.Next())
            .Take(SampleSize)
            .ToList();
        var localOk = await TryDirectBlockstorePreflightAsync(
            targetNode, cids, vmId, MinPassRate, ct);
        if (localOk == true)
        {
            return true;
        }

        // ── Step 2: DHT walk fallback (original logic) ─────────────────────────
        if (targetNode.DhtInfo == null || string.IsNullOrEmpty(targetNode.DhtInfo.ListenAddress))
        {
            _logger.LogWarning(
                "VM {VmId}: target node {NodeId} has no DHT VM — skipping pre-flight",
                vmId, targetNode.Id);
            return true;
        }

        var ip = targetNode.DhtInfo.ListenAddress.Split(':')[0];
        var dhtApiUrl = $"http://{ip}:8080"; // dht-dashboard.py proxy

        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(35) };
        var passed = 0;
        var failed = 0;
        var indeterminate = 0;

        await Parallel.ForEachAsync(
            cids,
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (cid, token) =>
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    cts.CancelAfter(TimeSpan.FromSeconds(10));

                    var url = $"{dhtApiUrl}/providers/{Uri.EscapeDataString(cid)}";
                    using var response = await httpClient.GetAsync(url, cts.Token);
                    response.EnsureSuccessStatusCode();

                    var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cts.Token);
                    var hasProviders = json.TryGetProperty("providers", out var providersEl)
                        && providersEl.ValueKind == JsonValueKind.Array
                        && providersEl.GetArrayLength() > 0;

                    if (hasProviders)
                        Interlocked.Increment(ref passed);
                    else
                        Interlocked.Increment(ref failed);
                }
                catch
                {
                    // HTTP failure (including 503 cold-DHT from Finding 1).
                    // Excluded from both numerator and denominator — same
                    // semantic as LazysyncManager's indeterminate path.
                    Interlocked.Increment(ref indeterminate);
                }
            });

        var checkedTotal = passed + failed;
        if (checkedTotal == 0)
        {
            _logger.LogWarning(
                "VM {VmId}: pre-flight all {Count} sampled CIDs indeterminate — " +
                "target DHT unreachable",
                vmId, indeterminate);
            return false;
        }

        var passRate = (double)passed / checkedTotal;
        _logger.LogInformation(
            "VM {VmId}: pre-flight {Passed}/{Checked} passed ({Indeterminate} indeterminate, {Rate:P0})",
            vmId, passed, checkedTotal, indeterminate, passRate);

        return passRate >= MinPassRate;
    }

    /// <summary>
    /// Asks the target's blockstore directly which CIDs it already holds for this VM,
    /// via GET /owners/{vmId} on the blockstore HTTP API. Returns true if the target
    /// holds at least minPassRate of the ChunkMap CIDs locally — a stronger signal
    /// than DHT FindProviders for the "can target reconstruct" question, because it
    /// removes the DHT lookup as a dependency in exactly the case where the DHT has
    /// collapsed but the target still has the data.
    ///
    /// Returns false if the blockstore is reachable but coverage is below threshold,
    /// or null if the blockstore is unreachable / BlockStoreInfo is missing.
    /// In both non-true cases the caller falls through to the DHT walk.
    /// </summary>
    private async Task<bool?> TryDirectBlockstorePreflightAsync(
        Node targetNode,
        List<string> chunkMapCids,
        string vmId,
        double minPassRate,
        CancellationToken ct)
    {
        if (targetNode.BlockStoreInfo == null
            || string.IsNullOrEmpty(targetNode.BlockStoreInfo.ListenAddress))
        {
            return null;
        }

        var ip = targetNode.BlockStoreInfo.ListenAddress.Split(':')[0];
        var port = targetNode.BlockStoreInfo.ApiPort > 0
            ? targetNode.BlockStoreInfo.ApiPort
            : 5090;
        var hasUrl = $"http://{ip}:{port}/blocks/has";

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

            // POST /blocks/has: raw CID presence check independent of ownership
            // metadata. Blocks fetched via reconstruction (GET /blocks/{cid}?owner=)
            // or bitswap are physically present even if not indexed under /owners/{vmId}.
            var requestBody = JsonContent.Create(new { cids = chunkMapCids });
            using var response = await httpClient.PostAsync(hasUrl, requestBody, cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogDebug(
                    "VM {VmId}: /blocks/has returned {Status} — falling through to DHT walk",
                    vmId, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cts.Token);
            if (!json.TryGetProperty("present", out var presentEl)
                || presentEl.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var held = presentEl.GetArrayLength();
            var holdRate = (double)held / chunkMapCids.Count;

            if (holdRate >= minPassRate)
            {
                _logger.LogInformation(
                    "VM {VmId}: pre-flight passed via direct blockstore check — " +
                    "target holds {Held}/{Total} ChunkMap CIDs locally ({Rate:P0})",
                    vmId, held, chunkMapCids.Count, holdRate);
                return true;
            }

            _logger.LogInformation(
                "VM {VmId}: target blockstore holds {Held}/{Total} ChunkMap CIDs " +
                "locally ({Rate:P0}, threshold {MinRate:P0}) — falling through to DHT walk",
                vmId, held, chunkMapCids.Count, holdRate, minPassRate);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex,
                "VM {VmId}: target blockstore pre-flight unreachable at {Url} — " +
                "falling through to DHT walk",
                vmId, hasUrl);
            return null;
        }
    }
}

/// <summary>
/// Background service to clean up deleted VMs
/// </summary>
public class CleanupService : BackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CleanupService> _logger;
    private readonly TimeSpan _cleanupInterval = TimeSpan.FromHours(1);
    private readonly TimeSpan _deletedRetention = TimeSpan.FromDays(7);

    public CleanupService(
        IServiceProvider serviceProvider,
        ILogger<CleanupService> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Cleanup Service started");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _serviceProvider.CreateScope();
                var dataStore = scope.ServiceProvider.GetRequiredService<Persistence.DataStore>();
                
                await TrimEventHistoryAsync(dataStore);
                await CleanupStaleCommandAcks(dataStore);
                await CleanupExpiredCommands(dataStore);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during cleanup");
            }

            await Task.Delay(_cleanupInterval, stoppingToken);
        }
    }

    /// <summary>For a node to build a new VM's disk from a snapshot.</summary>
    private static readonly TimeSpan SnapshotPatience = TimeSpan.FromHours(3);

    /// <summary>
    /// Handle commands that have been waiting for ack too long (5 minutes default)
    /// </summary>
    private async Task CleanupExpiredCommands(DataStore dataStore)
    {
        var timeout = TimeSpan.FromMinutes(5);
        var now = DateTime.UtcNow;

        var timedOutCommands = dataStore.PendingCommandAcks.Values
            .Where(cmd => cmd.Age > timeout)
            .ToList();

        foreach (var command in timedOutCommands)
        {
            _logger.LogWarning(
                "Command {CommandId} ({Type}) for resource {ResourceId} timed out after {Age}s - no acknowledgment received",
                command.CommandId, command.Type, command.TargetResourceId, command.Age.TotalSeconds);

            // Mark associated VM as error if it exists and is in a waiting state
            var vm = await dataStore.GetVmAsync(command.TargetResourceId);
            if (vm?.Move != null && vm.ActiveCommandId == command.CommandId)
                continue; // VmMover knows how long each step of a move may take
            if (vm is { FromSnapshot: not null, Status: VmStatus.Provisioning } && command.Age < SnapshotPatience &&
                await dataStore.GetNodeAsync(vm.NodeId) is { Status: NodeStatus.Online })
                continue; // the blocks may come from other nodes, as fast as their lines are
            if (!string.IsNullOrEmpty(command.TargetResourceId) &&
                vm != null)
            {
                if (vm.Status == VmStatus.Provisioning || vm.Status == VmStatus.Deleting)
                {
                    var lifecycleManager = _serviceProvider.GetRequiredService<IVmLifecycleManager>();
                    await lifecycleManager.TransitionAsync(
                        vm.Id,
                        VmStatus.Error,
                        TransitionContext.Timeout(
                            command.Type.ToString(),
                            $"{command.Type} timed out - no acknowledgment received from node after {timeout.TotalMinutes} minutes"));

                    _logger.LogWarning(
                        "Marked VM {VmId} as Error due to command timeout",
                        vm.Id);

                    // Roll back a migration authority transfer that timed out with no
                    // ack (target went silent). Treat as retryable: restore NodeId to
                    // the source so the scan re-evaluates next cycle. Re-fetch after
                    // TransitionAsync to avoid a stale overwrite.
                    var timedOutVm = await dataStore.GetVmAsync(vm.Id);
                    if (timedOutVm != null &&
                        !string.IsNullOrEmpty(timedOutVm.MigrationSourceNodeId))
                    {
                        timedOutVm.NodeId = timedOutVm.MigrationSourceNodeId;
                        timedOutVm.TargetNodeId = null;
                        timedOutVm.MigrationSourceNodeId = null;
                        timedOutVm.PushMessage(
                            $"Migration timed out with no acknowledgment. " +
                            "Returned to the migration queue.",
                            VmMessageLevel.Warning, "migration");
                        timedOutVm.UpdatedAt = DateTime.UtcNow;
                        await dataStore.SaveVmAsync(timedOutVm);
                    }
                }

                // Always clear ActiveCommandId after timeout — regardless of prior status.
                // If not cleared, the migration scanner's ActiveCommandId == null filter
                // permanently excludes this VM and it can never be re-attempted.
                var vmAfterTimeout = await dataStore.GetVmAsync(command.TargetResourceId);
                if (vmAfterTimeout != null && vmAfterTimeout.ActiveCommandId == command.CommandId)
                {
                    var restarting = vmAfterTimeout.IsRestarting;
                    vmAfterTimeout.ExpireActiveCommand();
                    vmAfterTimeout.UpdatedAt = DateTime.UtcNow;
                    await dataStore.SaveVmAsync(vmAfterTimeout);
                    if (restarting)
                        await _serviceProvider.GetRequiredService<IVmNotificationService>().BroadcastStatusAsync(
                            vmAfterTimeout.Id, vmAfterTimeout.OwnerId, vmAfterTimeout.Status, vmAfterTimeout.StatusMessage);
                    _logger.LogDebug(
                        "Cleared ActiveCommandId on VM {VmId} after timeout",
                        command.TargetResourceId);
                }
            }

            // Remove from tracking
            dataStore.PendingCommandAcks.TryRemove(command.CommandId, out _);
        }

        if (timedOutCommands.Any())
        {
            _logger.LogWarning(
                "Handled {Count} timed-out commands",
                timedOutCommands.Count);
        }
    }

    private Task CleanupStaleCommandAcks(DataStore dataStore)
    {
        var staleCommands = dataStore.PendingCommandAcks.Values
        .Where(cmd =>
            !string.IsNullOrEmpty(cmd.TargetResourceId) &&
            !dataStore.GetActiveVMs().Select(v => v.Id).Contains(cmd.TargetResourceId))
        .Select(cmd => cmd.CommandId)
        .ToList();

        foreach (var commandId in staleCommands)
        {
            dataStore.PendingCommandAcks.TryRemove(commandId, out _);
        }

        if (staleCommands.Any())
        {
            _logger.LogInformation(
                "Cleaned up {Count} stale command acknowledgment entries",
                staleCommands.Count);
        }

        return Task.CompletedTask;
    }

    private Task TrimEventHistoryAsync(Persistence.DataStore dataStore)
    {
        // Event history is already bounded in DataStore, but we can do additional cleanup here
        return Task.CompletedTask;
    }
}
