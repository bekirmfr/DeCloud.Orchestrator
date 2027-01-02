using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Microsoft.Extensions.Options;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;
using Orchestrator.Services.VmScheduling;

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
/// A VM can get a new size on the way. If it stays on its node, only 2 and the start are left
/// of all this: see <see cref="StayAsync"/>. The same for a VM that goes back to a snapshot:
/// see <see cref="GoBackToAsync"/>.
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
    private readonly VmPartners _partners;
    private readonly ISchedulingConfigService _config;
    private readonly IConstraintEvaluator _constraints;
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

    private readonly NoticeService _notices;
    private readonly SnapshotNodes _snapshots;
    private readonly PlatformNodes _platformNodes;

    private const int BlocksPerQuestion = 250; // about 15 KB, and as much for the answer

    /// <summary>For a whole count, as others wait for it. The next count goes on where it stopped.</summary>
    private static readonly TimeSpan CountPatience = TimeSpan.FromSeconds(20);

    public VmMover(
        DataStore dataStore, IVmSchedulingService scheduling, IVmService vms, IVmLifecycleManager lifecycle,
        IVmNotificationService notifications, VmRebuilder rebuilder, CreditLimit creditLimit, VmPartners partners,
        ISchedulingConfigService config, IConstraintEvaluator constraints, IHttpClientFactory http,
        IOptions<MoveOptions> options, NoticeService notices, SnapshotNodes snapshots, PlatformNodes platformNodes, ILogger<VmMover> logger)
    {
        _dataStore = dataStore;
        _scheduling = scheduling;
        _vms = vms;
        _lifecycle = lifecycle;
        _notifications = notifications;
        _rebuilder = rebuilder;
        _creditLimit = creditLimit;
        _partners = partners;
        _config = config;
        _constraints = constraints;
        _http = http.CreateClient();
        _options = options.Value;
        _notices = notices;
        _snapshots = snapshots;
        _platformNodes = platformNodes;
        _logger = logger;
    }

    // ── What the owner asks for ──────────────────────────────────────────────

    /// <summary>
    /// The size that a VM gets, null if it has it already.
    /// Throws if the VM can't have it on any node.
    /// </summary>
    public async Task<VmSize?> SizeAsync(VirtualMachine vm, int virtualCpuCores, long memoryBytes, long diskBytes)
    {
        var now = vm.Spec;
        if ((now.VirtualCpuCores, now.MemoryBytes, now.DiskBytes) == (virtualCpuCores, memoryBytes, diskBytes)) return null;

        var refusal =
            now.DeploymentMode == DeploymentMode.Container || now.GpuMode == GpuMode.Passthrough
                ? "The size of a container, or of a VM with its own graphics card, can't be changed yet."
            : diskBytes < now.DiskBytes ? "A disk can only grow: files could be lost if it got smaller."
            : virtualCpuCores < 1 || memoryBytes < 256L * 1024 * 1024 ? "A VM needs at least 1 CPU core and 256 MB of memory."
            : null;
        var size = new VmSize
        {
            VirtualCpuCores = virtualCpuCores,
            MemoryBytes = memoryBytes,
            DiskBytes = diskBytes,
        };
        size = size with { ComputePointCost = (await _config.GetConfigAsync()).PointsFor(now.With(size)) };
        refusal ??= (await _dataStore.GetTemplateOfVmAsync(vm))?.WhyTooSmall(now.With(size), now);
        return refusal == null ? size : throw new MoveRefusedException("INVALID_SIZE", refusal);
    }

    /// <summary>These rules, those that the author of the VM's template fixed, and what the owner's credits can pay for.</summary>
    public async Task<List<Constraint>> RulesAsync(VirtualMachine vm, List<Constraint>? constraints) =>
        await _creditLimit.WithOwnNodesAsync(
            vm, (await _dataStore.GetTemplateOfVmAsync(vm))?.WithFixedRules(constraints) ?? constraints);

    /// <summary>
    /// The VM's own node, or why the VM can't stay there with this size and these rules.
    /// Null if that node is gone.
    /// </summary>
    public async Task<MoveTarget?> OwnNodeAsync(VirtualMachine vm, List<Constraint> rules, VmSize? size, CancellationToken ct)
    {
        if (await _dataStore.GetNodeAsync(vm.NodeId) is not { } node) return null;
        var rejection = WhyNotStay(vm, node, rules, size)
            ?? (GrowthSpec(vm, rules, size) is { } growth ? await _scheduling.ValidateNodeForVmAsync(node, growth, ct) : null);
        return new MoveTarget(
            node, size == null ? vm.BillingInfo.HourlyRateCrypto : (await _rebuilder.RateAsync(vm, node, size)).Total, rejection,
            rejection == NodeTerms.NotAccepted ? node.Terms : null);
    }

    /// <summary>Why the VM can't stay on its node, whatever room is free there.</summary>
    private string? WhyNotStay(VirtualMachine vm, Node node, List<Constraint> rules, VmSize? size) =>
        WhichRuleFails(rules, node)
        ?? (size == null ? null
            : node.Status != NodeStatus.Online ? "Node not online"
            : !node.CanChangeVmSize ? "The node's program is too old to change the size of a VM. Its operator has to update it"
            : node.Terms?.AcceptedBy(vm.Spec.AcceptedTerms) == false ? NodeTerms.NotAccepted
            : null);

    /// <summary>The first of these rules that the node breaks, as the scheduler says it.</summary>
    public string? WhichRuleFails(IEnumerable<Constraint>? rules, Node node) =>
        (rules ?? []).Select((r, i) => (Number: i, Result: _constraints.Evaluate(r, node))).Where(r => !r.Result.Passed)
            .Select(r => $"Constraint #{r.Number} failed: {r.Result.RejectionReason}").FirstOrDefault();

    /// <summary>What the VM's own node must have free for its new size. Null if nothing: a smaller VM always fits.</summary>
    private static VmSpec? GrowthSpec(VirtualMachine vm, List<Constraint> rules, VmSize? size)
    {
        var growth = vm.Spec.GrowthTo(vm.Spec.With(size));
        growth.Constraints = rules;
        return growth is { MemoryBytes: 0, DiskBytes: 0, ComputePointCost: 0 } ? null : growth;
    }

    /// <summary>
    /// The VM as one of several that are placed together: where it is, what it needs there and
    /// elsewhere, and what keeps it from staying or from leaving.
    /// </summary>
    /// <param name="rules">From <see cref="RulesAsync"/>.</param>
    /// <param name="size">From <see cref="SizeAsync"/>. Null if it stays the same.</param>
    /// <param name="changes">Whether the rules or the size are other than the VM's own.</param>
    public async Task<PlacementPart> AsPartAsync(
        string name, VirtualMachine vm, List<Constraint> rules, VmSize? size, bool changes)
    {
        // One that moves already counts as being where it goes.
        var home = await _dataStore.GetNodeAsync(vm.Move?.TargetNodeId ?? vm.NodeId ?? "");
        var fixedHere = WhyNotChange(vm)?.Message;
        return new PlacementPart(name, SpecForMove(vm, rules, size, home))
        {
            Home = home,
            WhyNotStay = changes && fixedHere != null ? fixedHere
                : home == null ? "This VM's node is gone."
                : WhyNotStay(vm, home, rules, size),
            WhyNotMove = fixedHere ?? WhyNotMove(vm, home)?.Message,
            Growth = GrowthSpec(vm, rules, size),
        };
    }

    /// <summary>Why neither the VM's place nor its size or rules can be changed now, or null if they can.</summary>
    internal static MoveRefusedException? WhyNotChange(VirtualMachine vm, bool forItsUpgrade = false) =>
        vm.Move != null ? new("ALREADY_MOVING", "This VM is already being moved.")
        : vm.Upgrade != null && !forItsUpgrade ? new("UPGRADING", "This VM is being upgraded. Try again when that is done.")
        : vm.ComplianceHold ? new("VM_HELD", "This VM is administratively held and cannot be moved.")
        : vm.Status != VmStatus.Running || vm.Role != VmRole.General
            ? new("INVALID_STATE", "Only a running VM can be changed or moved. Start it first.")
        : null;

    /// <summary>Why the VM can't leave its node, or null if it can.</summary>
    private static MoveRefusedException? WhyNotMove(VirtualMachine vm, Node? source) =>
        vm.Spec.DeploymentMode == DeploymentMode.Container
            ? new("NOT_SUPPORTED", "A container has no disk of its own, so it can't be moved. Deploy it again instead.")
        : source is not { BlockStoreInfo: not null, Status: NodeStatus.Online }
            ? new("NO_BLOCK_STORE", "This VM's node is offline or has no block store, so its disk can't be copied.")
        : null;

    /// <summary>
    /// All online nodes but the VM's own, the best first, with what the VM would cost there.
    /// The disk holds programs for one kind of processor, so only nodes with the same will do.
    /// </summary>
    public async Task<List<MoveTarget>> TargetsAsync(
        VirtualMachine vm, List<Constraint> rules, VmSize? size, CancellationToken ct)
    {
        var spec = SpecForMove(vm, rules, size, await _dataStore.GetNodeAsync(vm.NodeId));
        var targets = new List<MoveTarget>();
        foreach (var scored in await _scheduling.GetScoredNodesForVmAsync(spec, ct))
            if (scored.Node.Id != vm.NodeId)
                targets.Add(new MoveTarget(
                    scored.Node, (await _rebuilder.RateAsync(vm, scored.Node, size)).Total, scored.RejectionReason, scored.TermsToAccept));
        return targets.OrderBy(t => t.RejectionReason != null).ToList();
    }

    /// <summary>What a node must offer to take the VM in.</summary>
    private static VmSpec SpecForMove(VirtualMachine vm, List<Constraint> rules, VmSize? size, Node? source)
    {
        var spec = vm.Spec.With(size);
        spec.ReplicationFactor = Math.Max(1, spec.ReplicationFactor); // it needs a block store there
        spec.Constraints =
        [
            .. rules,
            new Constraint
            {
                Target = ConstraintTargets.Node.Cpu.Architecture,
                Operator = ConstraintOperators.Eq,
                Value = source?.Architecture ?? "x86_64"
            }
        ];
        return spec;
    }

    /// <param name="size">From <see cref="SizeAsync"/>. Null if it stays the same.</param>
    /// <param name="nodeId">Null: the best other node that the rules allow. The VM's own: it stays there.</param>
    /// <param name="byOwner">Whether the owner asks for it: then their credit must allow a higher price.</param>
    /// <param name="forNoMore">Only to a node where the VM costs no more than now.</param>
    public async Task StartAsync(
        string vmId, List<Constraint>? constraints, VmSize? size, string? nodeId, bool waitForOwner, bool byOwner, CancellationToken ct,
        bool forNoMore = false)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            var vm = await _dataStore.GetVmAsync(vmId) ?? throw new MoveRefusedException("NOT_FOUND", "VM not found.");
            if (WhyNotChange(vm) is { } fixedHere) throw fixedHere;

            var rules = await RulesAsync(vm, constraints);
            if (nodeId == vm.NodeId)
            {
                await StayAsync(vm, rules, size, ct);
                return;
            }
            var source = await _dataStore.GetNodeAsync(vm.NodeId);
            if (WhyNotMove(vm, source) is { } stuck) throw stuck;

            var targets = await TargetsAsync(vm, rules, size, ct);
            if (forNoMore) targets.RemoveAll(t => t.HourlyRate > vm.BillingInfo.HourlyRateCrypto);
            // Its owner is warned and decides; a move that nobody asked for must not break a solution.
            var partners = byOwner ? [] : await _partners.OfAsync(vm);
            targets.RemoveAll(t => partners.Any(p => !p.Allows(t.Node)));
            var chosen = nodeId != null
                ? targets.FirstOrDefault(t => t.Node.Id == nodeId)
                : targets.FirstOrDefault(t => t.RejectionReason == null);
            if (chosen == null)
                throw new MoveRefusedException("NO_NODE", nodeId != null
                    ? "This node isn't available."
                    : $"No other node fits this VM and these rules now{(forNoMore ? " without costing more" : "")}" +
                      (partners.Count > 0 ? $", with the rules of its solution {partners[0].Solution}." : "."));
            if (chosen.RejectionReason != null)
                throw new MoveRefusedException("NODE_REJECTED", $"This node can't take the VM: {chosen.RejectionReason}");

            await BeginWithinCreditAsync(vm, chosen.HourlyRate, chosen.Node, byOwner, BeginAsync, ct);

            async Task BeginAsync()
            {
                var (reserved, rejection) = await _scheduling.ReserveNodeForVmAsync(
                    SpecForMove(vm, rules, size, source), chosen.Node.Id, ct: ct);
                if (reserved == null)
                    throw new MoveRefusedException("NODE_REJECTED", $"This node can't take the VM: {rejection}");

                await BeginHeldAsync(vm, chosen.Node, chosen.HourlyRate, rules, size, waitForOwner);
            }
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="action"/> while no move starts, goes on or ends, so that it can plan
    /// for several VMs and then begin (<see cref="BeginHeldAsync"/>).
    /// </summary>
    public async Task AloneAsync(Func<Task> action, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try { await action(); }
        finally { _oneAtATime.Release(); }
    }

    /// <summary>
    /// Begins a change that was checked, and whose room on <paramref name="node"/> is held: new
    /// rules, a new size where the VM is, or a move. Only for those that hold <see cref="_oneAtATime"/>.
    /// </summary>
    public async Task BeginHeldAsync(
        VirtualMachine vm, Node node, decimal hourlyRate, List<Constraint> rules, VmSize? size, bool waitForOwner)
    {
        if (node.Id == vm.NodeId && size == null)
        {
            KeepRules(vm, rules);
            await SaveAsync(vm, rules.Count == 0
                ? "The rules for where this VM may run were removed."
                : $"The rules for where this VM may run were changed ({rules.Count}). It stays on its node.");
            await _dataStore.ClearMetChangesAsync(vm);
            return;
        }

        vm.Move = new VmMove
        {
            SourceNodeId = vm.NodeId!,
            TargetNodeId = node.Id,
            TargetNodeName = node.Name,
            HourlyRate = hourlyRate,
            Size = size,
            Constraints = rules.Count > 0 ? rules : null,
            WaitForOwner = waitForOwner,
        };
        if (vm.Move.StaysOnNode)
        {
            await StepAsync(vm, VmMoveStep.Stopping, $"The VM is shut down to change its size to {Describe(vm.Spec.With(size))}.");
            await _vms.PerformVmActionAsync(vm.Id, VmAction.Stop, forMove: true);
            _logger.LogInformation("VM {VmId} changes to {Size} on node {NodeId}", vm.Id, size, node.Id);
            return;
        }
        _seen.Remove(vm.Id);
        await SaveAsync(vm, $"Moving to node {node.Name}. The VM keeps running while its disk is copied.");
        _logger.LogInformation("VM {VmId} moves from node {Source} to {Target}", vm.Id, vm.NodeId, node.Id);
    }

    /// <summary>
    /// The VM stays on its node. New rules only have to be written down. For a new size the VM
    /// is shut down, and its node changes it right before it starts it again.
    /// </summary>
    private async Task StayAsync(VirtualMachine vm, List<Constraint> rules, VmSize? size, CancellationToken ct)
    {
        var node = await OwnNodeAsync(vm, rules, size, ct) ?? throw new MoveRefusedException("NO_NODE", "This VM's node is gone.");
        if (node.RejectionReason != null)
            throw new MoveRefusedException("NODE_REJECTED", $"The VM can't stay on its node: {node.RejectionReason}");

        if (size == null)
        {
            await BeginHeldAsync(vm, node.Node, node.HourlyRate, rules, size, waitForOwner: false);
            return;
        }

        await BeginWithinCreditAsync(vm, node.HourlyRate, node.Node, byOwner: true, async () =>
        {
            var (reserved, rejection) = await _scheduling.ReserveNodeForVmAsync(
                vm.Spec.GrowthTo(vm.Spec.With(size)), node.Node.Id, bypassChecks: true, ct: ct);
            if (reserved == null) throw new MoveRefusedException("NODE_REJECTED", $"The VM can't stay on its node: {rejection}");
            await BeginHeldAsync(vm, node.Node, node.HourlyRate, rules, size, waitForOwner: false);
        }, ct);
    }

    /// <summary>
    /// The VM goes back to a snapshot: its node builds the disk while the VM runs on, then the VM
    /// is shut down and starts with that one. Whatever goes wrong before that, it keeps its own.
    /// </summary>
    public async Task GoBackToAsync(string vmId, VmSnapshot snapshot, CancellationToken ct)
    {
        await _oneAtATime.WaitAsync(ct);
        try
        {
            var vm = await _dataStore.GetVmAsync(vmId) ?? throw new MoveRefusedException("NOT_FOUND", "VM not found.");
            // One that is off may be so because its disk is broken.
            var forItsUpgrade = vm.Upgrade is { Stage: VmUpgradeStage.GoingBack } upgrade && upgrade.SnapshotId == snapshot.Id;
            if (vm.Status != VmStatus.Stopped && WhyNotChange(vm, forItsUpgrade) is { } fixedHere) throw fixedHere;
            if (vm.Upgrade != null && !forItsUpgrade) throw new MoveRefusedException("UPGRADING", "This VM is being upgraded. Try again when that is done.");
            if (vm.Move != null) throw new MoveRefusedException("ALREADY_MOVING", "This VM is already being moved.");
            if (vm.ComplianceHold) throw new MoveRefusedException("VM_HELD", "This VM is administratively held.");

            async Task BeginAsync()
            {
                if (await _snapshots.BuildDiskAsync(vm, snapshot, ct) is { Work: null } refused)
                    throw new MoveRefusedException(refused.Unreachable ? "NODE_UNREACHABLE" : "REFUSED", refused.Refusal!);
                vm.Move = new VmMove
                {
                    SourceNodeId = vm.NodeId!,
                    TargetNodeId = vm.NodeId!,
                    HourlyRate = vm.BillingInfo.HourlyRateCrypto,
                    Constraints = vm.Spec.Constraints,
                    SnapshotId = snapshot.Id,
                };
                await SaveAsync(vm, $"Going back to the snapshot {snapshot.Name}. Its disk is being built" +
                    (vm.Status == VmStatus.Running ? "; the VM keeps running until then." : "."));
                _logger.LogInformation("VM {VmId} goes back to snapshot {SnapshotId}", vm.Id, snapshot.Id);
            }

            // It starts at the end, so one that is off must be paid for like any that is started.
            if (vm.Status == VmStatus.Running) await BeginAsync();
            else if (await _creditLimit.StartAsync(vm.OwnerId!, [(vm, vm.BillingInfo.HourlyRateCrypto, vm.NodeId)], BeginAsync, ct) is { } refusal)
                throw new MoveRefusedException("INSUFFICIENT_BALANCE", refusal);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>Whether the node has built the disk of the snapshot, so that the VM can be shut down.</summary>
    private async Task<bool> IsDiskBuiltAsync(VirtualMachine vm, CancellationToken ct)
    {
        var move = vm.Move!;
        var answer = await _snapshots.DiskBuiltAsync(vm, move.SnapshotId!, ct);
        if (answer.Unreachable)
        {
            if (DateTime.UtcNow - move.LastProgressAt > _options.BuildPatience)
                await EndAsync(vm, "The VM's node gave no answer, so the VM keeps its disk.", VmMessageLevel.Error);
            return false;
        }
        switch (answer.Work?.State)
        {
            case SnapshotWorkState.Ready:
                return true;
            case SnapshotWorkState.Working:
                // The first of its blocks may have to come from another node, over a slow line.
                if (move.Count(answer.Work.BlocksDone, answer.Work.BlocksTotal ?? 0, DateTime.UtcNow)) await SaveAsync(vm);
                return false;
            default:
                await EndAsync(vm, $"The disk could not be built, so the VM keeps the one it has. {answer.Work?.Error ?? answer.Refusal ?? "Its node was interrupted. Please try again."}",
                    VmMessageLevel.Error);
                return false;
        }
    }

    private static void KeepRules(VirtualMachine vm, List<Constraint>? rules)
    {
        vm.Spec.Constraints = rules is { Count: > 0 } ? rules : null;
        vm.NonCompliantSince = null;
        vm.NonComplianceReason = null;
    }

    public static string Describe(VmSpec spec)
    {
        const double gb = 1024.0 * 1024 * 1024;
        return FormattableString.Invariant(
            $"{spec.VirtualCpuCores} CPU core{(spec.VirtualCpuCores == 1 ? "" : "s")}, {spec.MemoryBytes / gb:0.##} GB memory and {spec.DiskBytes / gb:0.##} GB disk");
    }

    /// <summary>What costs no more than now is always allowed, unless earned credits pay for it now and can't there.</summary>
    private async Task BeginWithinCreditAsync(
        VirtualMachine vm, decimal hourlyRate, Node node, bool byOwner, Func<Task> begin, CancellationToken ct)
    {
        if (!byOwner || hourlyRate <= vm.BillingInfo.HourlyRateCrypto
                && (_platformNodes.IsOwn(node) || !await _platformNodes.IsOwnAsync(vm.NodeId)))
            await begin();
        else if (await _creditLimit.StartAsync(vm.OwnerId!, [(vm, hourlyRate, node.Id)], begin, ct) is { } refusal)
            throw new MoveRefusedException("INSUFFICIENT_BALANCE", refusal);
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
            throw new MoveRefusedException("TOO_LATE", vm.Move.SnapshotId == null ? "The VM is already starting on the new node." : "The VM is already starting with the disk of the snapshot.");
        if (await MustLeaveAsync(vm))
            throw new MoveRefusedException("TERMS_NOT_ACCEPTED", "This VM can only stay if you accept the terms of its node.");
        await EndAsync(vm, vm.Move.SnapshotId == null ? "The move was cancelled. The VM stays where it is." : "Going back was cancelled. The VM keeps its disk.", VmMessageLevel.Info);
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
            await StartAsync(vmId, vm.Spec.Constraints, size: null, nodeId: null, waitForOwner: false, byOwner: false, ct);
            _logger.LogInformation("VM {VmId} is moved, its node breaks its rules: {Reason}", vmId, vm.NonComplianceReason);
        }
        catch (MoveRefusedException ex)
        {
            _fittedNowhereAt[vmId] = DateTime.UtcNow;
            var message = $"This VM's node no longer keeps to its rules ({vm.NonComplianceReason}), and it can't be moved yet: {ex.Message}";
            if (vm.StatusMessage != message) await SaveAsync(vm, message, VmMessageLevel.Warning);
            await TellAsync(vm, $"vm-breaks-rules:{vm.NonCompliantSince?.Ticks}", VmMessageLevel.Warning,
                $"The node of your VM {vm.Name} no longer keeps to the VM's rules ({vm.NonComplianceReason}), " +
                "and no other node can take it now. It is moved as soon as one can.");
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
            await TellAsync(vm, $"node-terms:{due.Ticks}", VmMessageLevel.Warning,
                $"The node of your VM {vm.Name} has new terms. Accept them or migrate the VM by {due:d MMM yyyy HH:mm} UTC. " +
                "After that it is moved to another node.");
            _logger.LogInformation("VM {VmId}: node {NodeId} has terms that its owner hasn't accepted; it is moved from {Due:u}", vmId, vm.NodeId, due);
            return;
        }
        if (due > DateTime.UtcNow || vm.Status != VmStatus.Running || vm.ComplianceHold || TriedJustNow(vmId)) return;
        try
        {
            await StartAsync(vmId, vm.Spec.Constraints, size: null, nodeId: null, waitForOwner: false, byOwner: false, ct, forNoMore: true);
            _logger.LogInformation("VM {VmId} is moved, its owner hasn't accepted the terms of node {NodeId}", vmId, vm.NodeId);
        }
        catch (MoveRefusedException ex)
        {
            _fittedNowhereAt[vmId] = DateTime.UtcNow;
            var message = $"The terms of this VM's node are not accepted, and it can't be moved yet: {ex.Message}";
            if (vm.Messages.Any(m => m.Text == message)) return;
            vm.LogMessage(message, VmMessageLevel.Warning, "move");
            await SaveAsync(vm);
            await TellAsync(vm, $"node-terms-over:{due.Ticks}", VmMessageLevel.Warning,
                $"The time to accept the new terms for your VM {vm.Name} is over. It keeps running until it can be moved to " +
                "a node that costs you no more.");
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
        if (move is { StaysOnNode: true, Step: VmMoveStep.Starting })
        {
            await (move.SnapshotId == null ? AdvanceNewSizeAsync(vm, target) : AdvanceGoingBackAsync(vm));
            return;
        }
        if (vm.NodeId == move.TargetNodeId && !move.StaysOnNode)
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
            case VmMoveStep.Copying when move.SnapshotId != null:
                if (vm.Status is not (VmStatus.Running or VmStatus.Stopped) || !await IsDiskBuiltAsync(vm, ct)) return;
                if (vm.Status == VmStatus.Stopped)
                    await StepAsync(vm, VmMoveStep.Stopping, "The disk is built.");
                else if (await _vms.PerformVmActionAsync(vm.Id, VmAction.Stop, forMove: true))
                    await StepAsync(vm, VmMoveStep.Stopping, "The disk is built. The VM is shut down to use it.");
                return;

            case VmMoveStep.Copying or VmMoveStep.Ready when vm.Status == VmStatus.Running:
                if (!await IsCopiedAsync(vm, target, ct)) return;
                if (move.WaitForOwner && !await MustLeaveAsync(vm))
                {
                    if (move.Step != VmMoveStep.Ready)
                    {
                        await StepAsync(vm, VmMoveStep.Ready, "The new node has a copy. The VM moves when you switch it over.");
                        await TellAsync(vm, $"vm-move-ready:{move.StartedAt.Ticks}", VmMessageLevel.Warning,
                            $"Your VM {vm.Name} is ready to move to node {move.TargetNodeName}. Switch it over when a short break suits you.");
                    }
                    return;
                }
                if (await _vms.PerformVmActionAsync(vm.Id, VmAction.Stop, forMove: true))
                    await StepAsync(vm, VmMoveStep.Stopping, "The new node has a copy. The VM is shut down to move.");
                return;

            case VmMoveStep.Stopping when vm.Status == VmStatus.Stopped && move.StaysOnNode:
                await StepAsync(vm, VmMoveStep.Starting, move.SnapshotId == null
                    ? "The VM is off. Its node changes the size and starts it again."
                    : "The VM is off. It starts with the disk of the snapshot.");
                await _vms.PerformVmActionAsync(vm.Id, VmAction.Start, forMove: true, size: move.Size, snapshotId: move.SnapshotId);
                return;

            case VmMoveStep.Stopping when vm.Status == VmStatus.Stopped:
                await StepAsync(vm, VmMoveStep.LastCopy, "The VM is off. Its last changes are being copied.");
                return;

            case VmMoveStep.Stopping when vm.Status is VmStatus.Error or VmStatus.Running:
                await EndAsync(vm, "The VM could not be shut down, so it stays where it is.", VmMessageLevel.Error);
                return;

            case VmMoveStep.Stopping when waited > _options.StopPatience && move.SnapshotId != null:
                // What is on the disk now is given up anyway, and a broken system may never shut down.
                move.LastProgressAt = DateTime.UtcNow;
                await SaveAsync(vm, "The VM didn't shut down in time, so it is switched off.");
                await _vms.PerformVmActionAsync(vm.Id, VmAction.ForceStop, forMove: true);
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

    /// <summary>
    /// Whatever goes wrong here, the node gives the VM its old size back, and
    /// <see cref="TenantVmReconciler"/> starts it.
    /// </summary>
    private async Task AdvanceNewSizeAsync(VirtualMachine vm, Node? node)
    {
        var move = vm.Move!;
        if (vm.Status == VmStatus.Running && move.HasNewSize && node != null)
        {
            vm.Spec = vm.Spec.With(move.Size);
            KeepRules(vm, move.Constraints);
            var rate = await _rebuilder.RateAsync(vm, node);
            vm.BillingInfo.HourlyRateCrypto = rate.Total;
            vm.BillingInfo.HourlyRateSplit = rate.ToCostSplit();
            await EndAsync(vm, $"The VM now has {Describe(vm.Spec)}.", VmMessageLevel.Info);
            await _dataStore.ClearMetChangesAsync(vm);
        }
        else if (vm.Status is VmStatus.Error or VmStatus.Stopped)
        {
            // "Start failed: NO_ROOM_FOR_SIZE: Not enough free memory on this node: ..."
            var why = vm.Status == VmStatus.Error && vm.StatusMessage is { Length: > 0 } said
                ? $" ({Regex.Replace(said, "^Start failed: ([A-Z_]+: )?", "").Trim().TrimEnd('.')})" : "";
            await EndAsync(vm, $"The VM didn't start with its new size{why}. It gets the old one back and starts again.", VmMessageLevel.Error);
        }
        else if (DateTime.UtcNow - move.LastProgressAt > _options.BuildPatience)
            await EndAsync(vm, "The node didn't report the new size in time, so the VM counts with its old one.", VmMessageLevel.Error);
    }

    /// <summary>If the VM doesn't start, its node puts its own disk back, and <see cref="TenantVmReconciler"/> starts it.</summary>
    private async Task AdvanceGoingBackAsync(VirtualMachine vm)
    {
        if (vm.Status == VmStatus.Running)
        {
            if (vm.Upgrade?.SnapshotId == vm.Move!.SnapshotId) vm.Upgrade!.WentBack = true;
            if (await _dataStore.GetSnapshotAsync(vm.Move.SnapshotId!) is { WalletEncryptedPassword: { } password })
                vm.Spec.WalletEncryptedPassword = password; // the disk has the password of that time
            await EndAsync(vm, "The VM went back to the snapshot and runs again.", VmMessageLevel.Info);
        }
        else if (vm.Status is VmStatus.Error or VmStatus.Stopped)
            await EndAsync(vm, "The VM didn't start with the disk of the snapshot. It keeps the one it had and starts again.", VmMessageLevel.Error);
        else if (DateTime.UtcNow - vm.Move!.LastProgressAt > _options.BuildPatience)
            await EndAsync(vm, "The node didn't report in time whether the VM started with the disk of the snapshot.", VmMessageLevel.Error);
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
        var stays = vm.Move!.StaysOnNode;
        vm.Move = null;
        // The VM may have been off for a move that failed. That isn't done to it again and again.
        if (vm.MoveForTermsAt <= DateTime.UtcNow) vm.MoveForTermsAt = DateTime.UtcNow + _options.TermsGrace;
        if (vm.LazysyncStatus == LazysyncStatus.Migrating)
            vm.LazysyncStatus = vm.Spec.ReplicationFactor > 0 ? LazysyncStatus.Replicating : LazysyncStatus.Pending;
        await SaveAsync(vm, message, level);
        _logger.LogInformation("VM {VmId}: move ended: {Message}", vm.Id, message);
        // Once a day, because a move that nobody asked for is tried again.
        if (level == VmMessageLevel.Error)
            await TellAsync(vm, $"vm-move-failed:{DateTime.UtcNow:yyyy-MM-dd}", VmMessageLevel.Warning,
                $"Your VM {vm.Name} could not be {(stays ? "changed" : "moved")}. {message}");
    }

    /// <summary>What the owner should know even if they don't look at the VM's page.</summary>
    private Task<bool> TellAsync(VirtualMachine vm, string occasion, VmMessageLevel level, string text) =>
        _notices.AddAsync(vm.OwnerId, $"{vm.Id}:{occasion}", level, text, $"/vms/{vm.Id}");

    private async Task SaveAsync(VirtualMachine vm, string? message = null, VmMessageLevel level = VmMessageLevel.Info)
    {
        if (message != null) vm.PushMessage(message, level, "move");
        vm.UpdatedAt = DateTime.UtcNow;
        await _dataStore.SaveVmAsync(vm);
        await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, vm.StatusMessage);
    }
}
