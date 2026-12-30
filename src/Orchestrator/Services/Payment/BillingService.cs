// src/Orchestrator/Services/Payment/BillingService.cs
// Updated: Uses BalanceService for balance validation (breaks circular dependency)

using DeCloud.Shared.Enums;
using Microsoft.Extensions.Options;
using Orchestrator.Interfaces;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;
using Orchestrator.Services.Settlement;
using System.Threading.Channels;

namespace Orchestrator.Services.Payment;

/// <summary>
/// Event-driven billing service with queue
/// UPDATED: Uses BalanceService for balance validation (no circular dependency)
/// 
/// Triggers:
/// 1. Periodic timer (Billing:PeriodicInterval, default 5 minutes) - bills all running VMs
/// 2. VM stop event - immediate billing
/// 3. Manual trigger - for admin/testing
/// 
/// Benefits over polling:
/// - No wasted cycles when no VMs running
/// - Immediate billing on VM stop
/// - Queue prevents overload
/// - Backpressure handling
/// </summary>
public class BillingService : BackgroundService
{
    private readonly DataStore _dataStore;
    private readonly ISettlementService _settlementService;
    private readonly IBalanceService _balanceService;
    private readonly IVmService _vmService;
    private readonly IVmNotificationService _notifications;
    private readonly NoticeService _notices;
    private readonly CreditLedger _credits;
    private readonly SnapshotCopies _snapshots;
    private readonly PlatformNodes _platformNodes;
    private readonly ILogger<BillingService> _logger;
    private readonly BillingOptions _options;
    private readonly PricingConfig _pricing;

    // Event-driven billing queue
    private readonly Channel<BillingEvent> _billingQueue;

    public BillingService(
        DataStore dataStore,
        ISettlementService settlementService,
        IBalanceService balanceService,
        IVmService vmService,
        IVmNotificationService notifications,
        NoticeService notices,
        CreditLedger credits,
        SnapshotCopies snapshots,
        PlatformNodes platformNodes,
        IOptions<BillingOptions> options,
        PricingConfig pricing,
        ILogger<BillingService> logger)
    {
        _dataStore = dataStore;
        _settlementService = settlementService;
        _balanceService = balanceService;
        _vmService = vmService;
        _notifications = notifications;
        _notices = notices;
        _credits = credits;
        _snapshots = snapshots;
        _platformNodes = platformNodes;
        _options = options.Value;
        _pricing = pricing;
        _logger = logger;

        // Create bounded channel (max 1000 pending events)
        _billingQueue = Channel.CreateBounded<BillingEvent>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Event-Driven Billing Service started");

        // Start periodic billing timer
        _ = Task.Run(() => PeriodicBillingTimerAsync(stoppingToken), stoppingToken);

        // Process billing events from queue
        await ProcessBillingQueueAsync(stoppingToken);


        _logger.LogInformation("Event-Driven Billing Service stopped");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // PUBLIC API - Enqueue Billing Events
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Enqueue a VM for billing
    /// Called when VM stops or needs immediate billing
    /// </summary>
    public async Task EnqueueBillingAsync(string vmId, BillingTrigger trigger, string? reason = null)
    {
        var evt = new BillingEvent
        {
            VmId = vmId,
            Trigger = trigger,
            Reason = reason,
            Timestamp = DateTime.UtcNow
        };

        await _billingQueue.Writer.WriteAsync(evt);

        _logger.LogDebug(
            "Billing queued: VM={VmId}, Trigger={Trigger}, Reason={Reason}",
            vmId, trigger, reason);
    }

    /// <summary>
    /// Enqueue all running VMs for billing
    /// Called by periodic timer
    /// </summary>
    public async Task EnqueueAllRunningVmsAsync()
    {
        // Stopping VMs still run until the node reports them shut off.
        var runningVms = _dataStore.GetActiveVMs()
            .Where(vm => vm.Status is VmStatus.Running or VmStatus.Stopping)
            .ToList();

        foreach (var vm in runningVms)
        {
            await EnqueueBillingAsync(vm.Id, BillingTrigger.Periodic);
        }

        _logger.LogDebug("Enqueued {Count} running VMs for periodic billing", runningVms.Count);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // PERIODIC BILLING TIMER
    // ═══════════════════════════════════════════════════════════════════════════

    private async Task PeriodicBillingTimerAsync(CancellationToken ct)
    {
        await Task.Delay(_options.InitialDelay, ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EnqueueAllRunningVmsAsync();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error enqueuing periodic billing");
            }

            await Task.Delay(_options.PeriodicInterval, ct);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // QUEUE PROCESSOR
    // ═══════════════════════════════════════════════════════════════════════════

    private async Task ProcessBillingQueueAsync(CancellationToken ct)
    {
        var totalProcessed = 0;
        await foreach (var evt in _billingQueue.Reader.ReadAllAsync(ct))
        {
            try
            {
                await ProcessVmBillingAsync(evt, ct);
                totalProcessed++;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing billing for VM {VmId}", evt.VmId);
            }
        }
        _logger.LogInformation("Processed {Count} billing events", totalProcessed);
    }

    private async Task ProcessVmBillingAsync(BillingEvent evt, CancellationToken ct)
    {
        var vm = await _dataStore.GetVmAsync(evt.VmId);
        if (vm == null)
        {
            _logger.LogWarning("VM {VmId} not found for billing", evt.VmId);
            return;
        }

        // Skip VMs that don't run (unless it's a stop event - bill final usage).
        // A Stopping VM still runs: the guest may take a while to shut down, or ignore it.
        if (vm.Status is not (VmStatus.Running or VmStatus.Stopping) && evt.Trigger != BillingTrigger.VmStop)
        {
            return;
        }

        // Skip system VMss
        if (vm.Category == VmCategory.System)
        {
            return;
        }

        // Guard: OwnerId and NodeId must be present for billing to proceed
        if (string.IsNullOrEmpty(vm.OwnerId))
        {
            _logger.LogWarning("VM {VmId}: OwnerId is null — skipping billing.", vm.Id);
            return;
        }

        if (string.IsNullOrEmpty(vm.NodeId))
        {
            _logger.LogWarning("VM {VmId}: NodeId is null — skipping billing.", vm.Id);
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // VM START — OPEN A FRESH PERIOD
        // ═══════════════════════════════════════════════════════════════════════
        // The period before the stop was already final-billed by VmStop; the
        // stop→start gap must not exist as billable time. Runs before the
        // staleness guard (a reset is valid regardless of heartbeat state).
        // Deliberately does NOT touch IsPaused — a balance-hold pause must
        // survive a restart, and only money may lift it.

        if (evt.Trigger == BillingTrigger.VmStart)
        {
            vm.BillingInfo.CurrentPeriodStart = DateTime.UtcNow;
            await _dataStore.SaveVmAsync(vm);
            _logger.LogInformation("VM {VmId}: billing period reset (VmStart)", vm.Id);
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // HEARTBEAT-STALENESS GUARD
        // ═══════════════════════════════════════════════════════════════════════
        // Billing follows node liveness. If the host hasn't heartbeat recently,
        // we cannot confirm the VM is operating — pause until heartbeat returns.
        // Replaces the prior attestation-based pause/verified-runtime logic.
        // A node behind CGNAT sends its heartbeat past the relay, so it can be fresh
        // while nobody reaches the VM: without a working relay billing waits as well.

        const string PauseReasonStaleHeartbeat = "Node heartbeat stale";
        const string PauseReasonNoRelay = "Node has no working relay";
        const string PauseReasonInsufficientBalance = "Insufficient balance";
        // Smallest amount worth billing.
        const decimal MinimumBillableCost = 0.0001m;
        var stalenessThreshold = TimeSpan.FromSeconds(90); // 3 missed cycles at 30s cadence
        var node = await _dataStore.GetNodeAsync(vm.NodeId);
        var heartbeatAge = DateTime.UtcNow - (node?.LastHeartbeat ?? DateTime.MinValue);
        if (node == null)
        {
            _logger.LogWarning(
                "VM {VmId}: NodeId {NodeId} does not resolve to a node — skipping billing",
                vm.Id, vm.NodeId);
            return;
        }
        var pauseReason = heartbeatAge > stalenessThreshold ? PauseReasonStaleHeartbeat
            : await _dataStore.LacksRelayAsync(node) ? PauseReasonNoRelay
            : null;

        if (pauseReason != null && evt.Trigger != BillingTrigger.VmStop)
        {
            if (!vm.BillingInfo.IsPaused)
            {
                _logger.LogWarning(
                    "VM {VmId}: pausing billing: {Reason} (node {NodeId}, last heartbeat {AgeSec:F0}s ago)",
                    vm.Id, pauseReason, vm.NodeId, heartbeatAge.TotalSeconds);
                vm.BillingInfo.IsPaused = true;
                vm.BillingInfo.PausedAt = DateTime.UtcNow;
                vm.BillingInfo.PauseReason = pauseReason;
                // Advance the period start so when the node returns we don't
                // bill the gap from now until resume.
                vm.BillingInfo.CurrentPeriodStart = DateTime.UtcNow;
                await _dataStore.SaveVmAsync(vm);
            }
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // PAUSED-STATE GUARD
        // ═══════════════════════════════════════════════════════════════════════
        // A pause ends when its cause is gone, whatever event brought us here: the
        // node can be reached again, or the balance is back.

        if (vm.BillingInfo.IsPaused)
        {
            // Check the credit itself instead of waiting for an event: purchases
            // confirm on-chain, on their own time. A few leftover cents don't count
            // as "back", or the VM would be started only to be stopped again. If the
            // credit cannot be read this throws and nothing changes: "we don't know"
            // must not stop a VM.
            var shouldResume =
                vm.BillingInfo.PauseReason != PauseReasonInsufficientBalance || // the node: it returned
                                                                                // early above if still away
                (await _balanceService.GetCreditAsync(vm.OwnerId)).Covers(
                    vm.BillingInfo.HourlyRateCrypto,
                    Elsewhere(vm.BillingInfo.HourlyRateCrypto, vm.BillingInfo.HourlyRateSplit?.Replication ?? 0m,
                        node, await GetPayableHoldersAsync(vm)));

            if (shouldResume)
            {
                var previousReason = vm.BillingInfo.PauseReason;
                vm.BillingInfo.IsPaused = false;
                vm.BillingInfo.PausedAt = null;
                vm.BillingInfo.PauseReason = null;
                // Start the next period at "now" so the gap is not billed.
                vm.BillingInfo.CurrentPeriodStart = DateTime.UtcNow;
                if (vm.BillingInfo.UnpaidStopAt != null)
                {
                    vm.BillingInfo.UnpaidStopAt = null;
                    vm.PushMessage("Your credit is back. This VM is paid for again.", VmMessageLevel.Info, "billing");
                }
                await _dataStore.SaveVmAsync(vm);
                _logger.LogInformation(
                    "VM {VmId}: billing RESUMED (trigger: {Trigger}, prior reason: {Reason})",
                    vm.Id, evt.Trigger, previousReason);
                // fall through to normal billing
            }
            else
            {
                // Unpaid time is never billed, not even when the VM stops.
                if (evt.Trigger != BillingTrigger.VmStop)
                    await StopUnpaidAsync(vm);
                return;
            }
        }

        // ═══════════════════════════════════════════════════════════════════════
        // CALCULATE BILLING PERIOD
        // ═══════════════════════════════════════════════════════════════════════

        var now = DateTime.UtcNow;
        var lastBillingAt = vm.BillingInfo.LastBillingAt ?? vm.StartedAt ?? now;
        var currentPeriodStart = vm.BillingInfo.CurrentPeriodStart ?? lastBillingAt;

        // The open period: everything since the last charge (or resume/start).
        var billingPeriod = now - currentPeriodStart;

        // Too short to charge on its own: leave the period OPEN. Nothing is
        // recorded and CurrentPeriodStart stays put, so the next cycle charges
        // this time together with its own. (Previously the period start was
        // advanced before this check, which silently dropped the time.)
        // Runtime is accrued only when a period is closed below, so nothing is
        // counted twice.
        if (billingPeriod < _options.MinimumPeriod && evt.Trigger != BillingTrigger.VmStop)
        {
            _logger.LogDebug(
                "VM {VmId}: period {Period:F2}min below the {Min:F2}min minimum — kept open for the next cycle",
                vm.Id, billingPeriod.TotalMinutes, _options.MinimumPeriod.TotalMinutes);
            return;
        }

        // Replication costs what is stored now; everything else keeps the price
        // the VM was scheduled at. A part whose holder is not there to be paid
        // is not charged.
        var holders = await GetPayableHoldersAsync(vm);
        if (vm.BillingInfo.HourlyRateSplit is { } rate)
        {
            rate.Replication = HourlyRateCalculator.ReplicationPerHour(
                _pricing, vm.Spec.ReplicationFactor, vm.CurrentManifestBlockCount ?? 0)
                * holders.Sum(h => h.Share);
            vm.BillingInfo.HourlyRateCrypto = rate.Total;
        }

        // Calculate billing cost
        var hourlyRate = vm.BillingInfo.HourlyRateCrypto;

        if (hourlyRate <= 0)
        {
            _logger.LogWarning(
                "VM {VmId} (owner={OwnerId}): HourlyRateCrypto is 0 — billing skipped. " +
                "Rate was never assigned during VM scheduling.",
                vm.Id, vm.OwnerId);
            return;
        }

        // With a stored split the charge is the sum of its parts, so the parts
        // recorded below always add up to exactly what the tenant pays.
        var billedHours = (decimal)billingPeriod.TotalHours;
        var split = vm.BillingInfo.HourlyRateSplit?.ForHours(billedHours);
        var cost = split?.Total ?? hourlyRate * billedHours;

        if (cost < MinimumBillableCost && evt.Trigger != BillingTrigger.VmStop)
        {
            // Same as above: keep the period open until it is worth charging.
            _logger.LogDebug(
                "VM {VmId}: cost {Cost:F6} USDC below the 0.0001 minimum — kept open for the next cycle",
                vm.Id, cost);
            return;
        }

        // Read the balance before closing the period. If it cannot be read (the
        // RPC server is down) this throws and the period simply stays open: "we
        // don't know" must not be treated as "no money".
        var credit = await _balanceService.GetCreditAsync(vm.OwnerId);
        var elsewhere = Elsewhere(cost, split?.Replication ?? 0m, node, holders);

        // From here the period is closed: either charged below, or (no funds)
        // deliberately not charged — the balance hold starts a fresh period on
        // resume, as before.
        vm.BillingInfo.VerifiedRuntime += billingPeriod;
        vm.BillingInfo.CurrentPeriodStart = now;

        if (cost < MinimumBillableCost)
        {
            // Only reachable on VmStop: a final remainder below 0.0001 USDC.
            await _dataStore.SaveVmAsync(vm);
            return;
        }

        // ═══════════════════════════════════════════════════════════════════════
        // BALANCE CHECK
        // ═══════════════════════════════════════════════════════════════════════

        if (!credit.Covers(cost, elsewhere))
        {
            _logger.LogWarning(
                "⚠️ Insufficient balance for user {UserId}, pausing billing for VM {VmId}",
                vm.OwnerId, vm.Id);

            vm.BillingInfo.IsPaused = true;
            vm.BillingInfo.PausedAt = now;
            vm.BillingInfo.PauseReason = PauseReasonInsufficientBalance;

            await _dataStore.SaveVmAsync(vm);
            if (evt.Trigger != BillingTrigger.VmStop)
                await StopUnpaidAsync(vm);
            return;
        }

        _logger.LogInformation(
            "Billing VM {VmId}: Period={Period}, Cost={Cost}, " +
            "Runtime={RuntimeMs}ms",
            vm.Id,
            billingPeriod,
            cost,
            vm.BillingInfo.VerifiedRuntime.TotalMilliseconds);

        // Update billing info (CurrentPeriodStart already set to `now` above)
        vm.BillingInfo.TotalBilled += cost;
        vm.BillingInfo.TotalRuntime += billingPeriod;
        vm.BillingInfo.LastBillingAt = now;

        // ═══════════════════════════════════════════════════════════════════════
        // PERSIST BILLING UPDATE & RECORD USAGE
        // ═══════════════════════════════════════════════════════════════════════

        await _dataStore.SaveVmAsync(vm);

        // The host is paid for running the VM, the holders of its copies for those.
        var replication = split?.Replication ?? 0m;
        if (split != null) split.Replication = 0m;

        var success = await _settlementService.RecordComputeUsageAsync(
            userId: vm.OwnerId!,
            vmId: vm.Id,
            nodeId: vm.NodeId!,
            amount: cost - replication,
            split: split,
            periodStart: currentPeriodStart,
            periodEnd: now);

        foreach (var (nodeId, amount) in Divide(replication, holders))
            success &= await _settlementService.RecordStorageRewardAsync(
                vm.OwnerId!, vm.Id, nodeId, amount, currentPeriodStart, now);

        if (!success)
        {
            _logger.LogWarning(
                "⚠️ Failed to record usage for VM {VmId} - user was billed {Cost} USDC but usage not recorded!",
                vm.Id, cost);
            return;
        }

        if (evt.Trigger != BillingTrigger.VmStop)
            await WarnIfCreditIsLowAsync(vm, new Credit(credit.Total - cost, credit.Elsewhere - elsewhere), elsewhere > 0m);

        _logger.LogInformation(
            "✓ Billed VM {VmId}: {Cost:F4} USDC for {Duration}, trigger={Trigger}, " +
            "lifetime_runtime={LifetimeRuntime:F2}min, total_billed={TotalBilled:F4} USDC",
            vm.Id,
            cost,
            billingPeriod,
            evt.Trigger,
            vm.BillingInfo.VerifiedRuntime.TotalMinutes,
            vm.BillingInfo.TotalBilled);
    }

    /// <summary>
    /// A running VM whose owner has no credit left: stop it. Its disk stays, and
    /// the owner can start it again after buying credits. The owner was warned
    /// earlier, when the credit got low (<see cref="WarnIfCreditIsLowAsync"/>).
    /// </summary>
    private async Task StopUnpaidAsync(VirtualMachine vm)
    {
        if (vm.BillingInfo.UnpaidStopAt == null)
        {
            var onlyEarned = (await _balanceService.GetCreditAsync(vm.OwnerId!)).OwnNodesOnly >= vm.BillingInfo.HourlyRateCrypto;
            var notice = onlyEarned
                ? "Stopped because your bought credits ran out. Earned credits only pay on DeCloud's own nodes. The disk is kept: buy credits to start it again."
                : "Stopped because your credit ran out. The disk is kept: buy credits to start it again.";
            vm.BillingInfo.UnpaidStopAt = DateTime.UtcNow;
            vm.PushMessage(notice, VmMessageLevel.Warning, "billing");
            await _dataStore.SaveVmAsync(vm);
            await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, notice);
            await TellOwnerAsync(vm, onlyEarned ? "bought-out" : "credit-out", VmMessageLevel.Error, onlyEarned
                ? "Your bought credits ran out, so your VMs outside DeCloud's own nodes are stopped. The disks are kept: buy credits to start them again."
                : "Your credit ran out, so your VMs are stopped. The disks are kept: buy credits to start them again.");
        }

        // Ask the guest to shut down first. If it is still Stopping a billing cycle
        // later, it ignored that: cut the power.
        var action = vm.Status == VmStatus.Stopping ? VmAction.ForceStop : VmAction.Stop;
        _logger.LogWarning("VM {VmId}: owner {OwnerId} has no credit left: {Action}", vm.Id, vm.OwnerId, action);
        await _vmService.PerformVmActionAsync(vm.Id, action);
    }

    /// <summary>
    /// Tell the owner once when the credit left after this charge lasts less than
    /// <see cref="BillingOptions.LowCreditWarning"/> at what their VMs cost now.
    /// </summary>
    /// <param name="paysOthers">Whether somebody else than DeCloud is paid for this VM, so that earned credits don't help.</param>
    private async Task WarnIfCreditIsLowAsync(VirtualMachine vm, Credit left, bool paysOthers)
    {
        // What the owner's VMs cost per hour: only those really being charged.
        var charged = (await _dataStore.GetVmsByUserAsync(vm.OwnerId!))
            .Where(v => v.Status == VmStatus.Running && v.BillingInfo?.IsPaused != true)
            .ToList();
        var snapshots = await _snapshots.PerHourAsync(vm.OwnerId!);
        var perHour = charged.Sum(v => v.BillingInfo?.HourlyRateCrypto ?? 0m) + snapshots.All;
        if (perHour <= 0m) return;

        var hours = Math.Min(left.Total / perHour, 100_000m);
        var bought = false;
        if (paysOthers && left.OwnNodesOnly > 0m)
        {
            var elsewhere = snapshots.Elsewhere;
            foreach (var v in charged)
                if (!await _platformNodes.IsOwnAsync(v.NodeId)) elsewhere += v.BillingInfo?.HourlyRateCrypto ?? 0m;
            bought = elsewhere > 0m && left.Elsewhere / elsewhere < hours;
            if (bought) hours = left.Elsewhere / elsewhere;
        }
        var lasts = TimeSpan.FromHours((double)hours);
        var credit = bought ? "Your bought credits last" : "Your credit lasts";
        if (lasts >= _options.LowCreditWarning)
        {
            if (vm.BillingInfo.LowCreditWarnedAt == null) return;
            vm.BillingInfo.LowCreditWarnedAt = null;
            await _dataStore.SaveVmAsync(vm);
            return;
        }

        if (vm.BillingInfo.LowCreditWarnedAt != null) return;

        var warning = $"{credit} about {CreditLimit.Describe(lasts)} at the current usage. " +
                      "This VM is stopped when it reaches zero. Buy credits to keep it running.";
        vm.BillingInfo.LowCreditWarnedAt = DateTime.UtcNow;
        vm.PushMessage(warning, VmMessageLevel.Warning, "billing");
        await _dataStore.SaveVmAsync(vm);
        await _notifications.BroadcastStatusAsync(vm.Id, vm.OwnerId, vm.Status, warning);
        await TellOwnerAsync(vm, "credit-low", VmMessageLevel.Warning,
            $"{credit} about {CreditLimit.Describe(lasts)} at the current usage. " +
            "Your VMs are stopped when it reaches zero. Buy credits to keep them running.");
    }

    /// <summary>
    /// The same behind the bell, but once for all of the owner's VMs, until they buy credits again.
    /// </summary>
    private async Task TellOwnerAsync(VirtualMachine vm, string occasion, VmMessageLevel level, string text)
    {
        var lastAdded = (await _credits.GetEntriesAsync(vm.OwnerId!)).FirstOrDefault()?.Id;
        await _notices.AddAsync(vm.OwnerId, $"{occasion}:{lastAdded}", level, text, "/wallet");
    }

    /// <summary>The nodes to pay for this VM's copies: online, and not the host itself (it may have become one by migration).</summary>
    private async Task<List<(string NodeId, decimal Share)>> GetPayableHoldersAsync(VirtualMachine vm)
    {
        var payable = new List<(string, decimal)>();
        foreach (var (nodeId, share) in vm.ReplicaShares ?? [])
        {
            if (nodeId != vm.NodeId && await _dataStore.GetNodeAsync(nodeId) is { Status: NodeStatus.Online } holder
                && !await _dataStore.LacksRelayAsync(holder))
                payable.Add((nodeId, share));
        }
        return payable;
    }

    /// <summary>
    /// The part of a cost that others than DeCloud are paid: the host, unless it is DeCloud's own
    /// node, and the holders of copies for which that is true.
    /// </summary>
    private decimal Elsewhere(decimal cost, decimal replication, Node host, List<(string NodeId, decimal Share)> holders)
    {
        var shares = holders.Sum(h => h.Share);
        var others = holders
            .Where(h => !_dataStore.ActiveNodes.TryGetValue(h.NodeId, out var node) || !_platformNodes.IsOwn(node))
            .Sum(h => h.Share);
        return (_platformNodes.IsOwn(host) ? 0m : cost - replication) + (shares > 0m ? replication * others / shares : 0m);
    }

    /// <summary>Divide an amount by share. The last holder takes what rounding leaves, so the parts add up exactly.</summary>
    private static IEnumerable<(string NodeId, decimal Amount)> Divide(
        decimal amount, List<(string NodeId, decimal Share)> holders)
    {
        var shares = holders.Sum(h => h.Share);
        var left = amount;
        for (var i = 0; i < holders.Count && left > 0m; i++)
        {
            var part = i == holders.Count - 1 ? left : Math.Round(amount * holders[i].Share / shares, 12);
            left -= part;
            if (part > 0m) yield return (holders[i].NodeId, part);
        }
    }
}