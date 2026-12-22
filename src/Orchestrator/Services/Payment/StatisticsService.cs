using Nethereum.Util;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Payment;

/// <summary>
/// Spending and earnings per day, week or month. Everything is added up from
/// the ledger when asked; there are no stored totals that could drift from it.
/// </summary>
public sealed class StatisticsService
{
    private readonly UsageLedger _ledger;
    private readonly DataStore _dataStore;

    public StatisticsService(UsageLedger ledger, DataStore dataStore)
    {
        _ledger = ledger;
        _dataStore = dataStore;
    }

    /// <summary>What each of a tenant's VMs cost, settled or not.</summary>
    public async Task<List<SpendingRow>> GetSpendingAsync(
        string userId, StatsPeriod period, DateTime from, TimeZoneInfo timeZone)
    {
        var totals = await _ledger.GetUserTotalsAsync(userId, period, from, timeZone);
        var vms = await _dataStore.GetVmLabelsAsync(totals.Select(t => t.VmId));

        return totals
            .GroupBy(t => (t.Start, t.VmId))
            .Select(g =>
            {
                var split = Add(g.Select(t => t.Split));
                var total = g.Sum(t => t.Cost);
                var fees = g.Where(t => t.Kind == UsageKind.TemplateFee).Sum(t => t.Cost);
                return new SpendingRow
                {
                    Start = g.Key.Start,
                    VmId = g.Key.VmId,
                    VmName = vms.GetValueOrDefault(g.Key.VmId)?.Name,
                    Total = total,
                    Resources = split,
                    TemplateFees = fees,
                    Unspecified = total - fees - split.Total
                };
            })
            .OrderBy(r => r.Start).ThenByDescending(r => r.Total)
            .ToList();
    }

    /// <summary>What a wallet earned from its nodes and as a template author, after the platform fee.</summary>
    public async Task<List<EarningsRow>> GetEarningsAsync(
        string wallet, StatsPeriod period, DateTime from, TimeZoneInfo timeZone)
    {
        var nodes = (await _dataStore.GetAllNodesAsync())
            .Where(n => string.Equals(n.WalletAddress, wallet, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(n => n.Id, n => n.Name);

        var totals = await _ledger.GetPayeeTotalsAsync(
            [wallet, wallet.ToLowerInvariant(), wallet.ConvertToEthereumChecksumAddress()],
            nodes.Keys, period, from, timeZone);
        var vms = await _dataStore.GetVmLabelsAsync(
            totals.Where(t => t.Kind == UsageKind.TemplateFee).Select(t => t.VmId));

        return totals
            .GroupBy(t => t.Kind == UsageKind.TemplateFee
                ? (t.Start, Source: "Template", Id: vms.GetValueOrDefault(t.VmId)?.TemplateId ?? "")
                : (t.Start, Source: "Node", Id: t.NodeId))
            .Select(g =>
            {
                // Each part shrinks by the platform fee as the whole did.
                static decimal Share(ChargeTotal t) => t.Cost == 0m ? 0m : t.NodeShare / t.Cost;
                var isNode = g.Key.Source == "Node";
                return new EarningsRow
                {
                    Start = g.Key.Start,
                    Source = g.Key.Source,
                    SourceId = g.Key.Id,
                    SourceName = isNode
                        ? nodes.GetValueOrDefault(g.Key.Id)
                        : vms.GetValueOrDefault(g.First().VmId)?.TemplateName,
                    Total = g.Sum(t => t.NodeShare),
                    Settled = g.Sum(t => t.SettledNodeShare),
                    Resources = Add(g.Select(t => t.Split.Times(Share(t)))),
                    Unspecified = isNode ? g.Sum(t => (t.Cost - t.Split.Total) * Share(t)) : 0m
                };
            })
            .OrderBy(r => r.Start).ThenByDescending(r => r.Total)
            .ToList();
    }

    private static CostSplit Add(IEnumerable<CostSplit> splits)
    {
        var sum = new CostSplit();
        foreach (var s in splits)
        {
            sum.Cpu += s.Cpu;
            sum.Memory += s.Memory;
            sum.Storage += s.Storage;
            sum.Bandwidth += s.Bandwidth;
            sum.Gpu += s.Gpu;
            sum.Replication += s.Replication;
        }
        return sum;
    }
}
