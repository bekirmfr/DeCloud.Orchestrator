using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Microsoft.Extensions.Options;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;

namespace Orchestrator.Services;

/// <summary>
/// How long a move waits for a step before the VM goes back ("Move" configuration section).
/// </summary>
public sealed class MoveOptions
{
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Between two counts of the copy while the VM runs. The questions share the new node's
    /// line with the copy itself.
    /// </summary>
    public TimeSpan CountInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>For a VM's owner to accept new terms of its node, or to move it themselves.</summary>
    public TimeSpan TermsGrace { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Before a VM that has to leave its node, but fits nowhere, is tried again.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>For the VM to shut down. A guest may ignore it.</summary>
    public TimeSpan StopPatience { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>While the VM is off, for the copy to come forward at all.</summary>
    public TimeSpan CopyPatience { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>For the new node to build the disk and start the VM.</summary>
    public TimeSpan BuildPatience { get; set; } = TimeSpan.FromMinutes(15);
}

/// <summary>Why a move can't start, in words for the VM's owner.</summary>
public sealed class MoveRefusedException(string code, string message) : Exception(message)
{
    public string Code => code;
}

/// <summary>A node that a VM could move to, or why it can't.</summary>
public sealed record MoveTarget(Node Node, decimal HourlyRate, string? RejectionReason, NodeTerms? TermsToAccept);

/// <summary>
/// Moves a VM to another node while both nodes are up:
///
///   1. The new node's block store gets a copy of the disk; the VM goes on running. The old
///      node and the stores do that by themselves once they know of the move: see
///      <see cref="NodeHeartbeatResponse"/> (MovingVmIds) and <see cref="GuestVm"/> (Next).
///   2. The VM is shut down, and the old node makes a last version from its disk.
///   3. Once the new store has every block of it, <see cref="VmRebuilder"/> has the new node
///      build the disk and start the VM.
///   4. It runs there, so the old node is told to delete its own (NodeService).
///
/// Whatever fails before 4, the VM starts again on the old node, which still has it: ending the
/// move is enough, because <see cref="TenantVmReconciler"/> starts a VM that is meant to run.
/// If the old node is lost on the way, the VM is rebuilt like any other.
///
/// Everything that a step needs to know is stored with the VM (<see cref="VmMove"/>).
/// </summary>
public sealed class VmMover : BackgroundService
{
    private readonly DataStore _dataStore;
    private readonly IVmSchedulingService _scheduling;
    private readonly IVmService _vms;
    private readonly IVmLifecycleManager _lifecycle;
    private readonly IVmNotificationService _notifications;
    private readonly VmRebuilder _rebuilder;
    private readonly CreditLimit _creditLimit;
    private readonly HttpClient _http;
    private readonly MoveOptions _options;
    private readonly ILogger<VmMover> _logger;
    private readonly SemaphoreSlim _oneAtATime = new(1);

    /// <summary>
    /// The blocks that the new node was seen to have during the current step of each move, and
    /// when it was asked last. Only for those that hold <see cref="_oneAtATime"/>.
    /// </summary>
    private readonly Dictionary<string, (HashSet<string> Blocks, DateTime AskedAt)> _seen = new();

    /// <summary>When a VM that has to leave its node last fitted nowhere. Only for the loop.</summary>
    private readonly Dictionary<string, DateTime> _fittedNowhereAt = new();

    private const int BlocksPerQuestion = 250; // about 15 KB, and as much for the answer

    /// <summary>For a whole count, as others wait for it. The next count goes on where it stopped.</summary>
    private static readonly TimeSpan CountPatience = TimeSpan.FromSeconds(20);

    public VmMover(
        DataStore dataStore, IVmSchedulingService scheduling, IVmService vms, IVmLifecycleManager lifecycle,
        IVmNotificationService notifications, VmRebuilder rebuilder, CreditLimit creditLimit, IHttpClientFactory http,
        IOptions<MoveOptions> options, ILogger<VmMover> logger)
    {
        _dataStore = dataStore;
        _scheduling = scheduling;
        _vms = vms;
        _lifecycle = lifecycle;
        _notifications = notifications;
        _rebuilder = rebuilder;
        _creditLimit = creditLimit;
        _http = http.CreateClient();
        _options = options.Value;
        _logger = logger;
    }

    // ── What the owner asks for ──────────────────────────────────────────────

    /// <summary>
    /// All online nodes but the VM's own, the best first, with what the VM would cost there.
    /// The disk holds programs for one kind of processor, so only nodes with the same will do.
    /// </summary>
    public async Task<List<MoveTarget>> TargetsAsync(VirtualMachine vm, List<Constraint>? constraints, CancellationToken ct)
    {
        var spec = SpecForMove(vm, constraints, await _dataStore.GetNodeAsync(vm.NodeId));
        var targets = new List<MoveTarget>();
        foreach (var scored in await _scheduling.GetScoredNodesForVmAsync(spec, ct))
            if (scored.Node.Id != vm.NodeId)
                targets.Add(new MoveTarget(
                    scored.Node, (await _rebuilder.RateAsync(vm, scored.Node)).Total, scored.RejectionReason, scored.TermsToAccept));
        return targets.OrderBy(t => t.RejectionReason != null).ToList();
    }

    /// <summary>What a node must offer to take the VM in.</summary>
    private static VmSpec SpecForMove(VirtualMachine vm, List<Constraint>? constraints, Node? source)
    {
        var spec = vm.Spec.Copy();
        spec.ReplicationFactor = Math.Max(1, spec.ReplicationFactor); // it needs a block store there
        spec.Constraints =
        [
            .. constraints ?? [],
            new Constraint
            {
                Target = ConstraintTargets.Node.Cpu.Architecture,
                Operator = ConstraintOperators.Eq,
                Value = source?.Architecture ?? "x86_64"
            }
        ];
        return spec;
    }

    /// <param name="nodeId">Null: the best node that the rules allow.</param>
    /// <param name="byOwner">Whether the owner asks for it: then their credit must allow a higher price.</param>
    /// <param name="forNoMore">Only to a node where the VM costs no more than now.</param>
    public async Task StartAsync(
        string vmId, List<Constraint>? constraints, string? nodeId, bool waitForOwner, bool byOwner, CancellationToken ct,
        bool forNoMore = false)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            var vm = await _dataStore.GetVmAsync(vmId) ?? throw new MoveRefusedException("NOT_FOUND", "VM not found.");
            if (vm.Move != null)
                throw new MoveRefusedException("ALREADY_MOVING", "This VM is already being moved.");
            if (vm.ComplianceHold)
                throw new MoveRefusedException("VM_HELD", "This VM is administratively held and cannot be moved.");
            if (vm.Status != VmStatus.Running || vm.Role != VmRole.General)
                throw new MoveRefusedException("INVALID_STATE", "Only a running VM can be moved. Start it first.");
            if (vm.Spec.DeploymentMode == DeploymentMode.Container)
                throw new MoveRefusedException("NOT_SUPPORTED", "A container has no disk of its own, so it can't be moved. Deploy it again instead.");
            if (await _dataStore.GetNodeAsync(vm.NodeId) is not { BlockStoreInfo: not null, Status: NodeStatus.Online } source)
                throw new MoveRefusedException("NO_BLOCK_STORE", "This VM's node is offline or has no block store, so its disk can't be copied.");

            var targets = await TargetsAsync(vm, constraints, ct);
            if (forNoMore) targets.RemoveAll(t => t.HourlyRate > vm.BillingInfo.HourlyRateCrypto);
            var chosen = nodeId != null
                ? targets.FirstOrDefault(t => t.Node.Id == nodeId)
                : targets.FirstOrDefault(t => t.RejectionReason == null);
            if (chosen == null)
                throw new MoveRefusedException("NO_NODE", nodeId != null
                    ? "This node isn't available."
                    : $"No other node fits this VM and these rules now{(forNoMore ? " without costing more" : "")}.");
            if (chosen.RejectionReason != null)
                throw new MoveRefusedException("NODE_REJECTED", $"This node can't take the VM: {chosen.RejectionReason}");

            // Somewhere that costs no more, a VM may always go.
            if (!byOwner || chosen.HourlyRate <= vm.BillingInfo.HourlyRateCrypto)
                await BeginAsync();
            else if (await _creditLimit.StartAsync(vm, chosen.HourlyRate, BeginAsync, ct) is { } refusal)
                throw new MoveRefusedException("INSUFFICIENT_BALANCE", refusal);

            async Task BeginAsync()
            {
                var (reserved, rejection) = await _scheduling.ReserveNodeForVmAsync(
                    SpecForMove(vm, constraints, source), chosen.Node.Id, ct: ct);
                if (reserved == null)
                    throw new MoveRefusedException("NODE_REJECTED", $"This node can't take the VM: {rejection}");

                vm.Move = new VmMove
                {
                    SourceNodeId = source.Id,
                    TargetNodeId = chosen.Node.Id,
                    TargetNodeName = chosen.Node.Name,
                    HourlyRate = chosen.HourlyRate,
                    Constraints = constraints is { Count: > 0 } ? constraints : null,
                    WaitForOwner = waitForOwner,
                };
                _seen.Remove(vm.Id);
                await SaveAsync(vm, $"Moving to node {chosen.Node.Name}. The VM keeps running while its disk is copied.");
                _logger.LogInformation("VM {VmId} moves from node {Source} to {Target}", vm.Id, source.Id, chosen.Node.Id);
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>The owner says that the VM may be shut down now.</summary>
    public Task SwitchOverAsync(string vmId, CancellationToken ct) => ChangeAsync(vmId, async vm =>
    {
        if (!vm.Move!.WaitForOwner) return;
        vm.Move.WaitForOwner = false;
        await SaveAsync(vm);
    }, ct);

    /// <summary>Until the new node starts the VM. If the VM is down already, it starts again where it was.</summary>
    public Task CancelAsync(string vmId, CancellationToken ct) => ChangeAsync(vmId, async vm =>
    {
        if (vm.Move!.Step == VmMoveStep.Starting)
            throw new MoveRefusedException("TOO_LATE", "The VM is already starting on the new node.");
        if (await MustLeaveAsync(vm))
            throw new MoveRefusedException("TERMS_NOT_ACCEPTED", "This VM can only stay if you accept the terms of its node.");
        await EndAsync(vm, "The move was cancelled. The VM stays where it is.", VmMessageLevel.Info);
    }, ct);

    private async Task ChangeAsync(string vmId, Func<VirtualMachine, Task> change, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            if (await _dataStore.GetVmAsync(vmId) is not { Move: not null } vm)
                throw new MoveRefusedException("NOT_MOVING", "This VM isn't being moved.");
            await change(vm);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    // ── The steps ────────────────────────────────────────────────────────────

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                foreach (var vmId in await _dataStore.GetNonCompliantVmIdsAsync())
                    await TryAsync(vmId, () => MoveNonCompliantAsync(vmId, stoppingToken));
                foreach (var vmId in await _dataStore.GetVmIdsWithNodeTermsAsync())
                    await TryAsync(vmId, () => WatchTermsAsync(vmId, stoppingToken));
                foreach (var vmId in await _dataStore.GetMovingVmIdsAsync())
                    await TryAsync(vmId, async () =>
                    {
                        await _oneAtATime.WaitAsync(stoppingToken);
                        try { await AdvanceAsync(vmId, stoppingToken); }
                        finally { _oneAtATime.Release(); }
                    });
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Moves could not be read; trying again");
            }
            await Task.Delay(_options.Interval, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    private async Task TryAsync(string vmId, Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex) { _logger.LogError(ex, "VM {VmId}: the move got no further this time", vmId); }
    }

    /// <summary>
    /// The VM's node no longer keeps to its rules, such as after its operator gave another
    /// country. So the VM is moved without its owner asking, to a node that does.
    /// </summary>
    private async Task MoveNonCompliantAsync(string vmId, CancellationToken ct)
    {
        if (await _dataStore.GetVmAsync(vmId) is not { Status: VmStatus.Running, Move: null, ComplianceHold: false } vm || TriedJustNow(vmId)) return;
        try
        {
            await StartAsync(vmId, vm.Spec.Constraints, nodeId: null, waitForOwner: false, byOwner: false, ct);
            _logger.LogInformation("VM {VmId} is moved, its node breaks its rules: {Reason}", vmId, vm.NonComplianceReason);
        }
        catch (MoveRefusedException ex)
        {
            _fittedNowhereAt[vmId] = DateTime.UtcNow;
            var message = $"This VM's node no longer keeps to its rules ({vm.NonComplianceReason}), and it can't be moved yet: {ex.Message}";
            if (vm.StatusMessage != message) await SaveAsync(vm, message, VmMessageLevel.Warning);
        }
    }

    /// <summary>
    /// The VM's node got new terms. Its owner has <see cref="MoveOptions.TermsGrace"/> to accept
    /// them or to move the VM themselves. Then it is moved, but never for a higher price, and as
    /// long as no node fits it keeps running where it is.
    /// </summary>
    private async Task WatchTermsAsync(string vmId, CancellationToken ct)
    {
        if (await _dataStore.GetVmAsync(vmId) is not { Move: null } vm) return;
        if (!NodeTerms.MissingFor(vm, await _dataStore.GetNodeAsync(vm.NodeId)))
        {
            if (vm.MoveForTermsAt == null) return;
            vm.MoveForTermsAt = null;
            await SaveAsync(vm);
            return;
        }
        if (vm.MoveForTermsAt is not { } due)
        {
            due = DateTime.UtcNow + _options.TermsGrace;
            vm.MoveForTermsAt = due;
            // For the log only: the VM's page shows the terms and the date itself.
            vm.LogMessage($"The node this VM runs on has new terms. Accept them or migrate the VM by {due:d MMM yyyy HH:mm} UTC. " +
                          "After that it is moved to another node.", VmMessageLevel.Warning, "move");
            await SaveAsync(vm);
            _logger.LogInformation("VM {VmId}: node {NodeId} has terms that its owner hasn't accepted; it is moved from {Due:u}", vmId, vm.NodeId, due);
            return;
        }
        if (due > DateTime.UtcNow || vm.Status != VmStatus.Running || vm.ComplianceHold || TriedJustNow(vmId)) return;
        try
        {
            await StartAsync(vmId, vm.Spec.Constraints, nodeId: null, waitForOwner: false, byOwner: false, ct, forNoMore: true);
            _logger.LogInformation("VM {VmId} is moved, its owner hasn't accepted the terms of node {NodeId}", vmId, vm.NodeId);
        }
        catch (MoveRefusedException ex)
        {
            _fittedNowhereAt[vmId] = DateTime.UtcNow;
            var message = $"The terms of this VM's node are not accepted, and it can't be moved yet: {ex.Message}";
            if (vm.Messages.Any(m => m.Text == message)) return;
            vm.LogMessage(message, VmMessageLevel.Warning, "move");
            await SaveAsync(vm);
        }
    }

    private bool TriedJustNow(string vmId)
    {
        if (!_fittedNowhereAt.TryGetValue(vmId, out var at)) return false;
        if (DateTime.UtcNow - at < _options.RetryInterval) return true;
        _fittedNowhereAt.Remove(vmId);
        return false;
    }

    /// <summary>The time to accept the terms of its node is over.</summary>
    private async Task<bool> MustLeaveAsync(VirtualMachine vm) =>
        vm.MoveForTermsAt <= DateTime.UtcNow &&
        await _dataStore.GetNodeAsync(vm.Move!.SourceNodeId) is { Terms: { } terms } && !terms.AcceptedBy(vm.Spec.AcceptedTerms);

    private async Task AdvanceAsync(string vmId, CancellationToken ct)
    {
        if (await _dataStore.GetVmAsync(vmId) is not { Move: { } move } vm) return;
        if (vm.Status is VmStatus.Deleting or VmStatus.Deleted)
        {
            vm.Move = null;
            await _dataStore.SaveVmAsync(vm);
            return;
        }

        var target = await _dataStore.GetNodeAsync(move.TargetNodeId);
        if (vm.NodeId == move.TargetNodeId)
        {
            // NodeService does this as soon as the VM runs, unless the Orchestrator restarts just then.
            if (vm.Status == VmStatus.Running)
                await _rebuilder.FinishMoveAsync(vm);
            else if (target?.Status != NodeStatus.Online)
                await GoBackAsync(vm, "The new node went offline before the VM ran there.");
            else if (DateTime.UtcNow - move.LastProgressAt > _options.BuildPatience)
                await GoBackAsync(vm, "The new node didn't start the VM in time.");
            return;
        }
        if (move.Step == VmMoveStep.Starting) // it couldn't, and NodeService has handed the VM back
        {
            await EndAsync(vm, "The new node couldn't start the VM. It stays where it was.", VmMessageLevel.Error);
            return;
        }

        var source = await _dataStore.GetNodeAsync(move.SourceNodeId);
        if (source?.Status is null or NodeStatus.Offline)
        {
            var wasDown = vm.Status is VmStatus.Stopping or VmStatus.Stopped;
            await EndAsync(vm, "The VM's node went offline during the move.", VmMessageLevel.Warning);
            // A running VM is marked by whoever noticed that the node is gone.
            if (wasDown) await _lifecycle.TransitionAsync(vm.Id, VmStatus.Error, TransitionContext.NodeOffline(move.SourceNodeId));
            return;
        }
        if (target?.Status != NodeStatus.Online)
        {
            await EndAsync(vm, "The new node went offline. The VM stays where it is.", VmMessageLevel.Error);
            return;
        }

        var waited = DateTime.UtcNow - move.LastProgressAt;
        switch (move.Step)
        {
            case VmMoveStep.Copying or VmMoveStep.Ready when vm.Status == VmStatus.Running:
                if (!await IsCopiedAsync(vm, target, ct)) return;
                if (move.WaitForOwner && !await MustLeaveAsync(vm))
                {
                    if (move.Step != VmMoveStep.Ready)
                        await StepAsync(vm, VmMoveStep.Ready, "The new node has a copy. The VM moves when you switch it over.");
                    return;
                }
                if (await _vms.PerformVmActionAsync(vm.Id, VmAction.Stop, forMove: true))
                    await StepAsync(vm, VmMoveStep.Stopping, "The new node has a copy. The VM is shut down to move.");
                return;

            case VmMoveStep.Stopping when vm.Status == VmStatus.Stopped:
                await StepAsync(vm, VmMoveStep.LastCopy, "The VM is off. Its last changes are being copied.");
                return;

            case VmMoveStep.Stopping when vm.Status is VmStatus.Error or VmStatus.Running:
                await EndAsync(vm, "The VM could not be shut down, so it stays where it is.", VmMessageLevel.Error);
                return;

            case VmMoveStep.Stopping when waited > _options.StopPatience:
                await EndAsync(vm, "The VM didn't shut down in time, so it stays where it is.", VmMessageLevel.Error);
                await _lifecycle.TransitionAsync(vm.Id, VmStatus.Running, TransitionContext.Heartbeat(vm.NodeId));
                return;

            case VmMoveStep.LastCopy when vm.Status == VmStatus.Running: // such as after a restart of its host
                await StepAsync(vm, VmMoveStep.Copying, "The VM runs again on its node. It is copied once more.");
                return;

            case VmMoveStep.LastCopy when move.LastVersion is { } last &&
                                          await _dataStore.GetManifestAsync(vm.Id) is { } manifest && manifest.Version == last &&
                                          await IsCopiedAsync(vm, target, ct):
                _seen.Remove(vm.Id);
                move.Step = VmMoveStep.Starting;
                move.LastProgressAt = DateTime.UtcNow;
                await _rebuilder.BuildAsync(
                    vm, target, manifest.RootCid, manifest.CurrentChunkMap,
                    $"Node {move.TargetNodeName} has the whole disk (v{last}) and starts the VM.");
                return;

            case VmMoveStep.LastCopy when waited > _options.CopyPatience:
                await EndAsync(vm, "The last changes didn't reach the new node, so the VM stays where it was.", VmMessageLevel.Error);
                return;
        }
    }

    /// <summary>Whether the new node's block store has every block of the newest version.</summary>
    private async Task<bool> IsCopiedAsync(VirtualMachine vm, Node target, CancellationToken ct)
    {
        var move = vm.Move!;
        // A VM without copies may have a list left from an earlier move. Those blocks are gone.
        if (await _dataStore.GetManifestAsync(vm.Id) is not { CurrentChunkMap.Count: > 0 } manifest ||
            vm.Spec.ReplicationFactor == 0 && manifest.RegisteredAt < move.StartedAt ||
            target.BlockStoreInfo is not { ListenAddress: { Length: > 0 } address } store)
            return false;

        var blocks = manifest.CurrentChunkMap.Values.Distinct().ToList();
        var (seen, askedAt) = _seen.GetValueOrDefault(vm.Id, ([], DateTime.MinValue));
        if (move.Step == VmMoveStep.Copying && DateTime.UtcNow - askedAt < _options.CountInterval) return false;

        // The whole list is long, so the store is asked in small portions, and only for the
        // blocks that it didn't have yet. What it answered counts even if a later portion fails.
        _seen[vm.Id] = (seen, DateTime.UtcNow);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(CountPatience);
        try
        {
            foreach (var portion in blocks.Where(b => !seen.Contains(b)).ToList().Chunk(BlocksPerQuestion))
            {
                using var response = await _http.PostAsJsonAsync(
                    $"http://{address.Split(':')[0]}:{(store.ApiPort > 0 ? store.ApiPort : 5090)}/blocks/has", new { cids = portion }, patience.Token);
                response.EnsureSuccessStatusCode();
                foreach (var block in (await response.Content.ReadFromJsonAsync<JsonElement>(patience.Token)).GetProperty("present").EnumerateArray())
                    seen.Add(block.GetString()!);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("VM {VmId}: the block store of node {NodeId} gave no answer: {Error}", vm.Id, target.Id,
                patience.IsCancellationRequested ? $"not done after {CountPatience.TotalSeconds:0} s" : ex.Message);
            return false;
        }

        var there = blocks.Count(seen.Contains);
        if (move.Count(there, blocks.Count, DateTime.UtcNow)) await SaveAsync(vm);
        return there == blocks.Count;
    }

    private async Task StepAsync(VirtualMachine vm, VmMoveStep step, string message)
    {
        _seen.Remove(vm.Id); // so before the new node builds the disk, it is asked about every block again
        vm.Move!.Step = step;
        vm.Move.LastProgressAt = DateTime.UtcNow;
        vm.Move.LastVersion = null;
        vm.Move.OffSince = step switch
        {
            VmMoveStep.Copying or VmMoveStep.Ready => null,
            VmMoveStep.Stopping => DateTime.UtcNow,
            _ => vm.Move.OffSince
        };
        await SaveAsync(vm, message);
    }

    /// <summary>Takes the VM back from the new node, which didn't get it to run.</summary>
    private async Task GoBackAsync(VirtualMachine vm, string reason)
    {
        // If the new node still answers, it is told to delete what it made.
        if (vm.ActiveCommandId != null) _dataStore.PendingCommandAcks.TryRemove(vm.ActiveCommandId, out _);
        vm.ActiveCommandId = null;
        vm.ActiveCommandType = null;
        vm.ActiveCommandIssuedAt = null;
        vm.NodeId = vm.Move!.SourceNodeId;
        vm.TargetNodeId = null;
        vm.MigrationSourceNodeId = null;
        await EndAsync(vm, $"{reason} It starts again where it was.", VmMessageLevel.Error);
        await _lifecycle.TransitionAsync(vm.Id, VmStatus.Error, TransitionContext.CommandFailed("", vm.NodeId));
    }

    private async Task EndAsync(VirtualMachine vm, string message, VmMessageLevel level)
    {
        _seen.Remove(vm.Id);
        vm.Move = null;
        // The VM may have been off for a move that failed. That isn't done to it again and again.
        if (vm.MoveForTermsAt <= DateTime.UtcNow) vm.MoveForTermsAt = DateTime.UtcNow + _options.TermsGrace;
        if (vm.LazysyncStatus == LazysyncStatus.Migrating)
            vm.LazysyncStatus = vm.Spec.ReplicationFactor > 0 ? LazysyncStatus.Replicating : LazysyncStatus.Pending;
        await SaveAsync(vm, message, level);
        _logger.LogInformation("VM {VmId}: move ended: {Message}", vm.Id, message);
    }

    private async Task SaveAsync(VirtualMachine vm, string? message = null, VmMessageLevel level = VmMessageLevel.Info)
    {
        if (message != null) vm.PushMessage(message, level, "move");
        vm.UpdatedAt = DateTime.UtcNow;
        await _dataStore.SaveVmAsync(vm);
        await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, vm.StatusMessage);
    }
}
