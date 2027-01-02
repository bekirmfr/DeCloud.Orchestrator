using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>Why something can't be done with a snapshot, in words for its owner.</summary>
public sealed class SnapshotRefusedException(string code, string message) : Exception(message)
{
    public string Code => code;
}

/// <summary>
/// Snapshots that customers take of their VMs:
///
///   1. The VM's node reads the disk while the VM runs, and gives the blocks to its own block store.
///   2. From then on the snapshot is on the list that the block stores go by, and they copy it to
///      other nodes by themselves (<see cref="BlockStoreService.GetGuestsAsync"/>).
///   3. <see cref="SnapshotCopies"/> sees the first whole copy there: it is ready, and charged for.
///
/// It stays until its owner deletes it, also if the VM is gone.
/// </summary>
public sealed class SnapshotService(
    DataStore dataStore, SnapshotNodes nodes, SnapshotCopies copies, CreditLimit creditLimit, PlatformNodes platformNodes,
    IConstraintEvaluator constraints, NoticeService notices, ILogger<SnapshotService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    /// <summary>How long a node may give no answer before the snapshot that it takes is given up.</summary>
    private static readonly TimeSpan AnswerPatience = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim _oneAtATime = new(1);

    /// <summary>Different blocks that a snapshot taken now would have, as far as that is known from the VM's copies.</summary>
    public async Task<int?> ExpectedBlocksAsync(VirtualMachine vm) =>
        vm.Spec.ReplicationFactor > 0 && await dataStore.GetManifestAsync(vm.Id) is { CurrentChunkMap: { Count: > 0 } map }
            ? map.Values.Distinct().Count() : null;

    /// <param name="ownerId">Who asks. The caller has checked that the VM is theirs.</param>
    /// <param name="deleteAt">When it is deleted by itself. Null: its owner decides.</param>
    public async Task<VmSnapshot> TakeAsync(
        VirtualMachine vm, string ownerId, string name, int numberOfCopies, CancellationToken ct, DateTime? deleteAt = null)
    {
        name = name.Trim();
        if (name.Length is 0 or > 60) throw new SnapshotRefusedException("INVALID_NAME", "Give the snapshot a name of up to 60 characters.");
        if (numberOfCopies is not (1 or 3 or 5)) throw new SnapshotRefusedException("INVALID_COPIES", "Choose 1, 3 or 5 copies.");
        if (vm.ComplianceHold) throw new SnapshotRefusedException("VM_HELD", "This VM is administratively held.");
        if (vm.Role != VmRole.General || vm.Spec.DeploymentMode == DeploymentMode.Container)
            throw new SnapshotRefusedException("NOT_SUPPORTED", "There are no snapshots of this kind of VM.");
        if (vm.Move != null) throw new SnapshotRefusedException("MOVING", "The VM is being changed or moved. Take the snapshot when that is done.");
        if (vm.Upgrade != null) throw new SnapshotRefusedException("UPGRADING", "The VM is being upgraded. Take the snapshot when that is done.");
        if (vm.Status is not (VmStatus.Running or VmStatus.Stopped) || await dataStore.GetNodeAsync(vm.NodeId) is not { } node)
            throw new SnapshotRefusedException("INVALID_STATE", "The VM must be running or stopped.");
        if ((await KeepersAsync(vm, node.Id)).Count == 0)
            throw new SnapshotRefusedException("NO_STORE", "No other node that fits this VM's rules can keep a snapshot now. Please try again later.");

        await _oneAtATime.WaitAsync(ct);
        try
        {
            var live = await dataStore.GetLiveSnapshotsAsync(ownerId);
            // Nobody is paid for it until it is copied, so only one at a time takes up room for free.
            if (live.Any(s => s.VmId == vm.Id && s.State != VmSnapshotState.Ready))
                throw new SnapshotRefusedException("BUSY", "Another snapshot of this VM is still being taken or copied.");
            // Often its size isn't known yet. Then this only asks whether there is any credit that can
            // pay for it, and FollowAsync asks again once the disk was read.
            if (await CreditRefusalAsync(ownerId, vm, node.Id, await ExpectedBlocksAsync(vm) ?? 1, numberOfCopies) is { } refusal)
                throw new SnapshotRefusedException("INSUFFICIENT_BALANCE", refusal);

            var snapshot = new VmSnapshot
            {
                OwnerId = ownerId, Name = name, VmId = vm.Id, VmName = vm.Name, NodeId = node.Id,
                Architecture = node.Architecture, DiskBytes = vm.Spec.DiskBytes, Copies = numberOfCopies,
                DeleteAt = deleteAt, WalletEncryptedPassword = vm.Spec.WalletEncryptedPassword,
            };
            // Before the node is asked, or its store could take the blocks for those of something unknown.
            await dataStore.AddSnapshotAsync(snapshot);
            var answer = await nodes.TakeAsync(snapshot, ct);
            if (answer.Work == null && !answer.Unreachable) // without an answer it may have begun all the same
            {
                await GiveUpAsync(snapshot, answer.Refusal!, tell: false);
                snapshot.State = VmSnapshotState.Deleted; // its owner reads the reason now
                await dataStore.SaveSnapshotAsync(snapshot);
                throw new SnapshotRefusedException("REFUSED", answer.Refusal!);
            }
            logger.LogInformation("Snapshot {SnapshotId} of VM {VmId} is taken on node {NodeId}", snapshot.Id, vm.Id, node.Id);
            return snapshot;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>The nodes that may keep it.</summary>
    private async Task<List<Node>> KeepersAsync(VirtualMachine vm, string hostId) =>
        (await dataStore.GetAllNodesAsync())
            .Where(n => n.Id != hostId && n is { Status: NodeStatus.Online, BlockStoreInfo: not null } && Allows(vm, n)).ToList();

    /// <summary>Why the owner's credit doesn't allow a snapshot of this many blocks, or null if it does.</summary>
    private async Task<string?> CreditRefusalAsync(string ownerId, VirtualMachine vm, string hostId, int blocks, int numberOfCopies)
    {
        var most = blocks * numberOfCopies * copies.RatePerBlockHour;
        // The stores choose among them by themselves, so it can be any.
        var elsewhere = (await KeepersAsync(vm, hostId)).All(platformNodes.IsOwn) ? 0m : most;
        return await creditLimit.RefusalAsync(ownerId, [], (most, elsewhere));
    }

    private bool Allows(VirtualMachine vm, Node node) =>
        (vm.Spec.Constraints ?? []).Where(c => ConstraintTargets.Node.BindsCopies(c.Target)).All(c => constraints.Evaluate(c, node).Passed);

    /// <summary>The owner's snapshot of this VM.</summary>
    public async Task<VmSnapshot> GetAsync(string ownerId, string vmId, string id) =>
        await dataStore.GetSnapshotAsync(id) is { } s && s.OwnerId == ownerId && s.VmId == vmId && s.State != VmSnapshotState.Deleted
            ? s : throw new SnapshotRefusedException("NOT_FOUND", "Snapshot not found.");

    /// <summary>The same, if a VM can be made from it.</summary>
    public async Task<VmSnapshot> GetReadyAsync(string ownerId, string vmId, string id) =>
        await GetAsync(ownerId, vmId, id) is { State: VmSnapshotState.Ready } s
            ? s : throw new SnapshotRefusedException("NOT_READY", "This snapshot is not ready yet.");

    public async Task DeleteAsync(VmSnapshot snapshot)
    {
        if (await dataStore.GetVmAsync(snapshot.VmId) is { } vm)
        {
            if (vm.ComplianceHold) throw new SnapshotRefusedException("VM_HELD", "This VM is administratively held.");
            if (vm.Upgrade?.SnapshotId == snapshot.Id)
                throw new SnapshotRefusedException("IN_USE", "The VM is being upgraded and may need this snapshot. Delete it when that is done.");
            if (vm.Move?.SnapshotId == snapshot.Id)
                throw new SnapshotRefusedException("IN_USE", "The VM is going back to this snapshot. Delete it when that is done.");
        }
        if (await dataStore.IsMadeFromSnapshotAsync(snapshot.Id))
            throw new SnapshotRefusedException("IN_USE", "A new VM is being made from this snapshot. Delete it when that VM runs.");
        await copies.ChargeAsync(snapshot, DateTime.UtcNow, final: true);
        snapshot.State = VmSnapshotState.Deleted;
        await dataStore.SaveSnapshotAsync(snapshot);
        logger.LogInformation("Snapshot {SnapshotId} of VM {VmId} was deleted", snapshot.Id, snapshot.VmId);
    }

    // ── While they are taken ─────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var snapshot in await BegunAsync(stoppingToken))
                    await FollowAsync(snapshot, stoppingToken);
                foreach (var snapshot in (await dataStore.GetLiveSnapshotsAsync()).Where(s => s.DeleteAt <= DateTime.UtcNow && s.State != VmSnapshotState.Taking))
                    try { await DeleteAsync(snapshot); }
                    catch (SnapshotRefusedException) { } // in use: later
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Snapshots could not be followed; trying again");
            }
            await Task.Delay(Interval, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    /// <summary>
    /// Those that nodes are taking. Waits for <see cref="TakeAsync"/>, which saves a snapshot before it
    /// asks the node: a node that hasn't heard of it yet answers like one that was interrupted.
    /// </summary>
    private async Task<List<VmSnapshot>> BegunAsync(CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            return (await dataStore.GetLiveSnapshotsAsync()).Where(s => s.State == VmSnapshotState.Taking).ToList();
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    private async Task FollowAsync(VmSnapshot snapshot, CancellationToken ct)
    {
        var (work, refusal, unreachable) = await nodes.TakenAsync(snapshot, ct);
        var now = DateTime.UtcNow;
        if (unreachable)
        {
            if (now - snapshot.LastAnswerAt > AnswerPatience)
                await GiveUpAsync(snapshot, "The VM's node could not be reached while the snapshot was taken.");
            return;
        }
        switch (work?.State)
        {
            case SnapshotWorkState.Working:
                snapshot.LastAnswerAt = now;
                snapshot.Progress = CopyProgress.Measure(
                    snapshot.Progress, work.BlocksDone, 0, work.BlocksTotal ?? 0, [], holderSilent: false, now);
                await dataStore.SaveSnapshotAsync(snapshot);
                return;
            case SnapshotWorkState.Ready when work.Lists is { Count: > 0 } lists:
                // From here on the stores keep it, also while nobody pays.
                if (await dataStore.GetVmAsync(snapshot.VmId) is { } vm && await CreditRefusalAsync(
                        snapshot.OwnerId, vm, snapshot.NodeId, work.BlocksTotal ?? 0, snapshot.Copies) is { } tooLittle)
                {
                    await GiveUpAsync(snapshot, tooLittle);
                    return;
                }
                snapshot.State = VmSnapshotState.Copying;
                snapshot.TakenAt = work.TakenAt;
                snapshot.Lists = lists;
                snapshot.Blocks = work.BlocksTotal ?? 0;
                snapshot.Readers = work.Readers;
                snapshot.Progress = null;
                await dataStore.SaveSnapshotAsync(snapshot);
                logger.LogInformation("Snapshot {SnapshotId} of VM {VmId}: {Blocks} blocks taken", snapshot.Id, snapshot.VmId, snapshot.Blocks);
                return;
            default:
                // None: its agent was restarted in the middle, and doesn't go on by itself.
                await GiveUpAsync(snapshot, work?.Error ?? refusal ?? "The VM's node was interrupted while it took the snapshot. Please take it again.");
                return;
        }
    }

    private async Task GiveUpAsync(VmSnapshot snapshot, string why, bool tell = true)
    {
        snapshot.State = VmSnapshotState.Failed;
        snapshot.Error = why;
        snapshot.Progress = null;
        if (!await dataStore.SaveSnapshotAsync(snapshot) || !tell) return;
        logger.LogWarning("Snapshot {SnapshotId} of VM {VmId} failed: {Error}", snapshot.Id, snapshot.VmId, why);
        await notices.AddAsync(snapshot.OwnerId, $"snapshot-failed:{snapshot.Id}", VmMessageLevel.Warning,
            $"The snapshot {snapshot.Name} of your VM {snapshot.VmName} could not be taken. {why}", $"/vms/{snapshot.VmId}");
    }
}
