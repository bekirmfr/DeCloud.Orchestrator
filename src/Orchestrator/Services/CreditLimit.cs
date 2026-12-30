using System.Collections.Concurrent;
using System.Globalization;
using DeCloud.Shared.Enums;
using Microsoft.Extensions.Options;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;
using Orchestrator.Services.Payment;
using Orchestrator.Services.VmScheduling;

namespace Orchestrator.Services;

/// <summary>
/// The only limit on what a customer may run: their credit must last for
/// <see cref="BillingOptions.LowCreditWarning"/> at the price of everything they run, the new
/// VM included, and cover the one-time template fees that are not charged yet. So nobody is
/// warned about low credit right after starting something.
///
/// Earned credits only pay for VMs on DeCloud's own nodes, and for no template. Everything else
/// must be covered by bought ones.
///
/// Asked when a VM is created, started, or moved to a node that costs more. A VM that already
/// runs is not touched by it: billing warns, and stops the VM once the credit is used up.
/// </summary>
public sealed class CreditLimit(
    DataStore dataStore, IBalanceService balance, SnapshotCopies snapshots, PlatformNodes platformNodes, ISchedulingConfigService scheduling,
    IOptions<PricingConfig> pricing, IOptions<BillingOptions> options)
{
    private readonly TimeSpan _duration = options.Value.LowCreditWarning;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _owners = new();

    /// <summary>
    /// Runs <paramref name="start"/> if the owner's credit allows all of <paramref name="starting"/>
    /// at once. One at a time per owner, so <paramref name="start"/> must store the VMs as ones
    /// that run: then the next one counts them.
    /// Throws if the credit can't be read; then nothing was started.
    /// </summary>
    /// <returns>Null, or the reason why it was not started.</returns>
    public async Task<string?> StartAsync(
        string ownerId, IReadOnlyList<(VirtualMachine Vm, decimal HourlyRate, string? NodeId)> starting, Func<Task> start,
        CancellationToken ct = default)
    {
        var owner = _owners.GetOrAdd(ownerId, _ => new SemaphoreSlim(1));
        await owner.WaitAsync(ct);
        try
        {
            if (await RefusalAsync(ownerId, starting) is { } refusal) return refusal;
            await start();
            return null;
        }
        finally
        {
            owner.Release();
        }
    }

    /// <summary>Why the owner's credit doesn't allow all of these at once, or null if it does.</summary>
    /// <param name="starting">New VMs, and running ones that will cost more, with the node each will be on. Without any, all is allowed.</param>
    /// <param name="newSnapshot">What a snapshot that is to be taken will cost per hour, and the part of it that others than DeCloud may be paid.</param>
    public async Task<string?> RefusalAsync(
        string ownerId, IReadOnlyList<(VirtualMachine Vm, decimal HourlyRate, string? NodeId)> starting,
        (decimal All, decimal Elsewhere)? newSnapshot = null)
    {
        if (starting.Count == 0 && newSnapshot == null) return null;
        var ids = starting.Select(s => s.Vm.Id).ToHashSet();

        // All that run or are about to. One that is shutting down soon costs nothing.
        var others = (await dataStore.GetVmsByUserAsync(ownerId))
            .Where(v => !ids.Contains(v.Id) && v.Status != VmStatus.Stopping)
            .ToList();

        var (perHour, elsewherePerHour) = await snapshots.PerHourAsync(ownerId);
        perHour += newSnapshot?.All ?? 0m;
        elsewherePerHour += newSnapshot?.Elsewhere ?? 0m;
        async Task AddAsync(decimal hourlyRate, string? nodeId)
        {
            perHour += hourlyRate;
            if (!await platformNodes.IsOwnAsync(nodeId)) elsewherePerHour += hourlyRate;
        }
        foreach (var s in starting) await AddAsync(s.HourlyRate, s.NodeId);
        foreach (var v in others)
            await AddAsync(Math.Max(v.BillingInfo.HourlyRateCrypto, v.Move?.HourlyRate ?? 0m), v.Move?.TargetNodeId ?? v.NodeId);
        var fees = 0m;
        foreach (var v in others.Concat(starting.Select(s => s.Vm)))
            if (await dataStore.GetTemplateOfVmAsync(v) is { } template)
                fees += template.FeeDue(v);

        var needed = perHour * (decimal)_duration.TotalHours + fees;
        var elsewhere = elsewherePerHour * (decimal)_duration.TotalHours + fees;
        var credit = await balance.GetCreditAsync(ownerId);
        if (credit.Covers(needed, elsewhere)) return null;

        var available = Math.Max(0m, credit.Total);
        if (available >= needed)
            return $"Earned credits only pay for {(newSnapshot == null ? "VMs on DeCloud's own nodes with free templates" : "what is kept on DeCloud's own nodes")}. You need {Credits(elsewhere, up: true)} "
                + $"bought credits to {(newSnapshot == null ? "run" : "keep")} this for {Describe(_duration)}{(others.Count > 0 ? " together with your other VMs" : "")}, "
                + $"and have {Credits(Math.Max(0m, credit.Elsewhere), up: false)}.";

        return $"You need {Credits(needed, up: true)} credits to {(newSnapshot == null ? "run" : "keep")} this for {Describe(_duration)}"
            + (others.Count > 0 ? " together with your other VMs" : "")
            + (fees > 0m ? $", including {Credits(fees, up: true)} in one-time template fees" : "")
            + $". You have {Credits(available, up: false)}.";
    }

    /// <summary>
    /// The rules for where a VM may run, and its copies: on DeCloud's own nodes if its owner has
    /// earned credits, and too few bought ones for this VM.
    /// </summary>
    public async Task<List<Constraint>> WithOwnNodesAsync(VirtualMachine vm, List<Constraint>? rules)
    {
        rules ??= [];
        if (string.IsNullOrEmpty(vm.OwnerId) || !await NeedsEarnedAsync(vm)
            || rules.Any(r => r is { Target: ConstraintTargets.Node.PlatformOwned, Operator: ConstraintOperators.Eq, Value: true }))
            return rules;
        return [.. rules, new Constraint
        {
            Target = ConstraintTargets.Node.PlatformOwned, Operator = ConstraintOperators.Eq, Value = true
        }];
    }

    private async Task<bool> NeedsEarnedAsync(VirtualMachine vm)
    {
        var credit = await balance.GetCreditAsync(vm.OwnerId!);
        if (credit.OwnNodesOnly <= 0m) return false;
        // A new VM has no price yet: that depends on its node.
        var hourlyRate = vm.BillingInfo.HourlyRateCrypto > 0m ? vm.BillingInfo.HourlyRateCrypto
            : HourlyRateCalculator.Calculate(vm.Spec, nodePricing: null, pricing.Value, await scheduling.GetConfigAsync()).Total;
        return credit.Elsewhere < hourlyRate * (decimal)_duration.TotalHours;
    }

    public static string Describe(TimeSpan time) =>
        time.TotalHours >= 2 ? $"{Math.Floor(time.TotalHours)} hours"
        : time.TotalMinutes >= 2 ? $"{Math.Floor(time.TotalMinutes)} minutes"
        : "a minute";

    /// <summary>Rounded so that the two numbers never look the same when the credit falls short.</summary>
    private static string Credits(decimal amount, bool up) =>
        ((up ? Math.Ceiling(amount * 10_000m) : Math.Floor(amount * 10_000m)) / 10_000m)
        .ToString("0.00##", CultureInfo.InvariantCulture);
}
