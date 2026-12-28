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
public sealed class CreditLimit(DataStore dataStore, IBalanceService balance, IOptions<BillingOptions> options)
{
    private readonly TimeSpan _duration = options.Value.LowCreditWarning;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _owners = new();

    /// <summary>
    /// Runs <paramref name="start"/> if the owner's credit allows <paramref name="vm"/> at
    /// <paramref name="hourlyRate"/>. One at a time per owner, so <paramref name="start"/> must
    /// store the VM as one that runs: then the next one counts it.
    /// Throws if the credit can't be read; then nothing was started.
    /// </summary>
    /// <returns>Null, or the reason why it was not started.</returns>
    public async Task<string?> StartAsync(
        VirtualMachine vm, decimal hourlyRate, Func<Task> start, CancellationToken ct = default)
    {
        var owner = _owners.GetOrAdd(vm.OwnerId!, _ => new SemaphoreSlim(1));
        await owner.WaitAsync(ct);
        try
        {
            if (await RefusalAsync(vm, hourlyRate) is { } refusal) return refusal;
            await start();
            return null;
        }
        finally
        {
            owner.Release();
        }
    }

    private async Task<string?> RefusalAsync(VirtualMachine vm, decimal hourlyRate)
    {
        // All that run or are about to. One that is shutting down soon costs nothing.
        var others = (await dataStore.GetVmsByUserAsync(vm.OwnerId!))
            .Where(v => v.Id != vm.Id && v.Status != VmStatus.Stopping)
            .ToList();

        var perHour = hourlyRate + others.Sum(v =>
            Math.Max(v.BillingInfo.HourlyRateCrypto, v.Move?.HourlyRate ?? 0m));
        var fees = 0m;
        foreach (var v in others.Append(vm))
            if (!string.IsNullOrEmpty(v.TemplateId) && await dataStore.GetTemplateByIdAsync(v.TemplateId) is { } template)
                fees += template.FeeDue(v);

        var needed = perHour * (decimal)_duration.TotalHours + fees;
        var available = await balance.GetAvailableBalanceAsync(vm.OwnerId!);
        if (available >= needed) return null;

        return $"You need {Credits(needed, up: true)} credits to run this for {Describe(_duration)}"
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
