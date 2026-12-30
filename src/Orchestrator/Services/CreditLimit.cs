using System.Collections.Concurrent;
using System.Globalization;
using DeCloud.Shared.Enums;
using Microsoft.Extensions.Options;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Balance;

namespace Orchestrator.Services;

/// <summary>
/// The only limit on what a customer may run: their credit must last for
/// <see cref="BillingOptions.LowCreditWarning"/> at the price of everything they run, the new
/// VM included, and cover the one-time template fees that are not charged yet. So nobody is
/// warned about low credit right after starting something.
///
/// Asked when a VM is created, started, or moved to a node that costs more. A VM that already
/// runs is not touched by it: billing warns, and stops the VM once the credit is used up.
/// </summary>
public sealed class CreditLimit(DataStore dataStore, IBalanceService balance, SnapshotCopies snapshots, IOptions<BillingOptions> options)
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
        string ownerId, IReadOnlyList<(VirtualMachine Vm, decimal HourlyRate)> starting, Func<Task> start,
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
    /// <param name="starting">New VMs, and running ones that will cost more. Without any, all is allowed.</param>
    /// <param name="newSnapshot">What a snapshot that is to be taken will cost per hour.</param>
    public async Task<string?> RefusalAsync(
        string ownerId, IReadOnlyList<(VirtualMachine Vm, decimal HourlyRate)> starting, decimal? newSnapshot = null)
    {
        if (starting.Count == 0 && newSnapshot == null) return null;
        var ids = starting.Select(s => s.Vm.Id).ToHashSet();

        // All that run or are about to. One that is shutting down soon costs nothing.
        var others = (await dataStore.GetVmsByUserAsync(ownerId))
            .Where(v => !ids.Contains(v.Id) && v.Status != VmStatus.Stopping)
            .ToList();

        var perHour = starting.Sum(s => s.HourlyRate) + others.Sum(v =>
            Math.Max(v.BillingInfo.HourlyRateCrypto, v.Move?.HourlyRate ?? 0m))
            + (newSnapshot ?? 0m) + await snapshots.PerHourAsync(ownerId);
        var fees = 0m;
        foreach (var v in others.Concat(starting.Select(s => s.Vm)))
            if (await dataStore.GetTemplateOfVmAsync(v) is { } template)
                fees += template.FeeDue(v);

        var needed = perHour * (decimal)_duration.TotalHours + fees;
        var available = await balance.GetAvailableBalanceAsync(ownerId);
        if (available >= needed) return null;

        return $"You need {Credits(needed, up: true)} credits to {(newSnapshot == null ? "run" : "keep")} this for {Describe(_duration)}"
            + (others.Count > 0 ? " together with your other VMs" : "")
            + (fees > 0m ? $", including {Credits(fees, up: true)} in one-time template fees" : "")
            + $". You have {Credits(available, up: false)}.";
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
