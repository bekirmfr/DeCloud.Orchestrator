using System.Globalization;
using System.Text.Json;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Microsoft.Extensions.Options;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Payment;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>
/// Has a node build a VM from its copies, after its own node was lost
/// (<see cref="Background.VmSchedulerService"/>) or because it is moved there
/// (<see cref="VmMover"/>), and settles what changes with the node once it runs.
/// </summary>
public sealed class VmRebuilder
{
    private readonly DataStore _dataStore;
    private readonly INodeCommandService _commands;
    private readonly IVmNotificationService _notifications;
    private readonly NoticeService _notices;
    private readonly ISchedulingConfigService _scheduling;
    private readonly DirectAccessService _directAccess;
    private readonly IBlockStoreService _blockStores;
    private readonly PricingConfig _pricing;
    private readonly ILogger<VmRebuilder> _logger;

    public VmRebuilder(
        DataStore dataStore, INodeCommandService commands, IVmNotificationService notifications,
        ISchedulingConfigService scheduling, DirectAccessService directAccess, IBlockStoreService blockStores,
        IOptions<PricingConfig> pricing, NoticeService notices, ILogger<VmRebuilder> logger)
    {
        _dataStore = dataStore;
        _commands = commands;
        _notifications = notifications;
        _notices = notices;
        _scheduling = scheduling;
        _directAccess = directAccess;
        _blockStores = blockStores;
        _pricing = pricing.Value;
        _logger = logger;
    }

    /// <summary>What a VM costs per hour on a node, or what it would cost with another size.</summary>
    public async Task<HourlyRateBreakdown> RateAsync(VirtualMachine vm, Node node, VmSize? size = null)
    {
        var spec = vm.Spec.With(size);
        // A whole GPU is billed by its memory.
        if (spec.GpuMode == GpuMode.Passthrough &&
            node.HardwareInventory.Gpus.FirstOrDefault()?.MemoryBytes is > 0 and var vram)
            spec.GpuVramBytes = vram;
        return HourlyRateCalculator.Calculate(
            spec, node.Pricing, _pricing, await _scheduling.GetConfigAsync(), CopyPricing.PerHour(vm, _pricing));
    }

    /// <summary>
    /// Hands the VM over to <paramref name="target"/> and has it built there from the given
    /// blocks. MigrationSourceNodeId says where it goes back to if that fails.
    /// </summary>
    public async Task BuildAsync(
        VirtualMachine vm, Node target, string rootCid, Dictionary<long, string> chunkMap, string message)
    {
        // NodeId is advanced to the target optimistically so the target's
        // success-heartbeat is adopted (orchestrator ownership check) rather than
        // flagged as a zombie. MigrationSourceNodeId records the origin so the
        // transfer can be rolled back if the create fails — see the failure
        // branch in ProcessCommandAcknowledgmentAsync and CleanupExpiredCommands.
        var commandId = Guid.NewGuid().ToString();
        var spec = vm.Spec.With(vm.Move?.Size); // the VM itself gets it once it runs there

        vm.MigrationSourceNodeId = vm.NodeId;
        vm.NodeId = target.Id;
        vm.TargetNodeId = target.Id;
        vm.Status = VmStatus.Provisioning;
        vm.LazysyncStatus = LazysyncStatus.Migrating;
        vm.ActiveCommandId = commandId;
        vm.ActiveCommandType = NodeCommandType.CreateVm;
        vm.ActiveCommandIssuedAt = DateTime.UtcNow;
        vm.UpdatedAt = DateTime.UtcNow;
        // Clear stale IP/access info from the source node: SetUpTemplateAsync in
        // VmLifecycleManager takes any PrivateIp for the VM's present address.
        // The correct IP arrives from the target node's first heartbeat.
        vm.NetworkConfig ??= new VmNetworkConfig();
        vm.NetworkConfig.PrivateIp = null;
        vm.NetworkConfig.IsIpAssigned = false;
        vm.AccessInfo = null;
        vm.PushMessage(message, VmMessageLevel.Info, "scheduler");

        // ── SSH key ──────────────────────────────────────────────────────────
        // See VmService.TryScheduleVmAsync for rationale.
        // Two scheduler entry points; both stamp.
        if (string.IsNullOrEmpty(vm.Spec.SshPublicKey) &&
            !string.IsNullOrEmpty(vm.OwnerId) &&
            _dataStore.Users.TryGetValue(vm.OwnerId, out var owner) &&
            owner.SshKeys.Any())
            vm.Spec.SshPublicKey = string.Join("\n", owner.SshKeys.Select(k => k.PublicKey));

        await _dataStore.SaveVmAsync(vm);
        await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, vm.StatusMessage);

        _dataStore.RegisterCommand(commandId, vm.Id, target.Id, NodeCommandType.CreateVm);

        // ── CreateVm command ─────────────────────────────────────────────────
        // Build through CreateVmPayload — the single source of truth, mirroring
        // VmService.CreateVmAsync. The migration is signalled implicitly by
        // ManifestRootCid + ChunkMap; cloud-init is left null so LibvirtVmManager
        // STEP 6 synthesises the minimal migration config. Enum encoding is owned
        // by the enum [JsonConverter]s — no hand-casting to int.
        var createPayload = new CreateVmPayload
        {
            VmId = vm.Id,
            Name = vm.Name,
            Category = vm.Category,
            Role = vm.Role,

            OwnerId = vm.OwnerId,
            OwnerWallet = vm.OwnerWallet,

            VirtualCpuCores = spec.VirtualCpuCores,
            MemoryBytes = spec.MemoryBytes,
            DiskBytes = spec.DiskBytes,
            QualityTier = vm.Spec.QualityTier,
            ComputePointCost = spec.ComputePointCost,

            GpuMode = vm.Spec.GpuMode,
            GpuVramBytes = vm.Spec.GpuVramBytes,

            DeploymentMode = vm.Spec.DeploymentMode,
            ContainerImage = vm.Spec.ContainerImage,
            // Forward the base image identity recorded at first deploy. URL is
            // the fetch hint; hash is the contract the target enforces. Empty
            // hash means the source's first deploy predated content-addressed
            // base images — the target will still verify the URL download as
            // best it can, but cross-node byte identity is not guaranteed.
            // See BASE_IMAGE_DESIGN.md §4.2.
            BaseImageUrl = vm.Spec.BaseImageUrl,
            BaseImageHash = vm.Spec.BaseImageHash,
            SshPublicKey = vm.Spec.SshPublicKey ?? "",

            ReplicationFactor = vm.Spec.ReplicationFactor,
            TargetNodeId = target.Id,

            ManifestRootCid = rootCid,
            ChunkMap = chunkMap,
        };

        await _commands.DeliverCommandAsync(target.Id, new NodeCommand(
            CommandId: commandId,
            Type: NodeCommandType.CreateVm,
            Payload: JsonSerializer.Serialize(createPayload),
            RequiresAck: true,
            TargetResourceId: vm.Id));

        _logger.LogInformation(
            "Migration command {CommandId} delivered to node {NodeId} for VM {VmId}",
            commandId, target.Id, vm.Id);
    }

    /// <summary>
    /// The new node has built the VM. Settles, before the VM counts as running again, what
    /// depends on its node: price, rules and custom ports. The caller saves the VM.
    /// </summary>
    /// <returns>What to tell its owner about the price, if it is on another node.</returns>
    public async Task<string?> SettleOnNewNodeAsync(VirtualMachine vm)
    {
        if (vm.MigrationSourceNodeId == null) return null;
        string? priceNews = null;

        if (vm.Move is { } move)
        {
            vm.Spec = vm.Spec.With(move.Size);
            vm.Spec.Constraints = move.Constraints;
        }
        if (await _dataStore.GetNodeAsync(vm.NodeId) is { } node)
        {
            var rate = await RateAsync(vm, node);
            priceNews = PriceNews(vm.BillingInfo.HourlyRateCrypto, rate.Total);
            vm.BillingInfo.HourlyRateCrypto = rate.Total;
            vm.BillingInfo.HourlyRateSplit = rate.ToCostSplit();
            if (vm.Spec.GpuMode == GpuMode.Passthrough &&
                node.HardwareInventory.Gpus.FirstOrDefault()?.MemoryBytes is > 0 and var vram)
                vm.Spec.GpuVramBytes = vram;
        }
        await _directAccess.LeaveNodeAsync(vm, vm.MigrationSourceNodeId);
        vm.MigrationSourceNodeId = null; // there is no way back any more: the old node may delete its own
        return priceNews;
    }

    /// <summary>The hourly rates in words, for a month of 30 days as everywhere on the website.</summary>
    internal static string PriceNews(decimal before, decimal now)
    {
        static string Month(decimal perHour) => (perHour * 24 * 30).ToString("0.00", CultureInfo.InvariantCulture);
        return Month(before) == Month(now)
            ? $"Its price stays the same: about {Month(now)} credits a month."
            : $"Its price is now about {Month(now)} credits a month instead of {Month(before)}, because the new node has other prices.";
    }

    /// <summary>
    /// A moved VM runs on its new node. Unlike after a loss, its other copies are still there,
    /// so the confirmed version stays; the new node's block store takes over the counting.
    /// </summary>
    public async Task FinishMoveAsync(VirtualMachine vm)
    {
        if (vm.Move is not { } move) return;
        var copied = vm.Spec.ReplicationFactor > 0;
        if (!copied)
            await _blockStores.DeleteManifestAsync(vm.Id); // the copy was only for the move
        else if (await _dataStore.GetManifestAsync(vm.Id) is { ConfirmedByStores: true } manifest)
        {
            manifest.ConfirmedByStores = false; // the new host's store has yet to do it
            await _dataStore.SaveManifestAsync(manifest);
        }

        vm.LazysyncStatus = copied ? LazysyncStatus.Replicating : LazysyncStatus.Pending;
        var off = move.OffSince is { } since ? $" It was off for {Math.Ceiling((DateTime.UtcNow - since).TotalMinutes):0} min." : "";
        vm.PushMessage($"Migrated to node {move.TargetNodeName}.{off}{(move.Size == null ? "" : $" It has its new size: {VmMover.Describe(vm.Spec)}.")}", VmMessageLevel.Info, "move");
        vm.Move = null;
        vm.UpdatedAt = DateTime.UtcNow;
        await _dataStore.SaveVmAsync(vm);
        await _dataStore.ClearMetChangesAsync(vm);
        await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, vm.StatusMessage);
        await _notices.AddAsync(vm.OwnerId, $"vm-moved:{vm.Id}:{move.StartedAt.Ticks}", VmMessageLevel.Info,
            $"Your VM {vm.Name} now runs on node {move.TargetNodeName}.{off}", $"/vms/{vm.Id}");
    }
}
