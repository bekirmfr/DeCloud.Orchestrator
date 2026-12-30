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
                var split = Add(g.Where(t => t.Kind != UsageKind.Snapshot).Select(t => t.Split));
                var total = g.Sum(t => t.Cost);
                var fees = g.Where(t => t.Kind == UsageKind.TemplateFee).Sum(t => t.Cost);
                var snapshots = g.Where(t => t.Kind == UsageKind.Snapshot).Sum(t => t.Cost);
                return new SpendingRow
                {
                    Start = g.Key.Start,
                    VmId = g.Key.VmId,
                    VmName = vms.GetValueOrDefault(g.Key.VmId)?.Name,
                    Total = total,
                    Resources = split,
                    TemplateFees = fees,
                    Snapshots = snapshots,
                    Unspecified = total - fees - snapshots - split.Total
                };
            })
            .OrderBy(r => r.Start).ThenByDescending(r => r.Total)
            .ToList();
    }

    /// <summary>What a wallet earned from its nodes and as a template author, after the platform fee.</summary>
    public async Task<List<EarningsRow>> GetEarningsAsync(
        string wallet, StatsPeriod period, DateTime from, TimeZoneInfo timeZone)
    {
        var nodes = await GetNodesOfAsync(wallet);
        var totals = await _ledger.GetPayeeTotalsAsync(Spellings(wallet), nodes.Keys, period, from, timeZone);
        return await ToEarningsRowsAsync(totals, nodes, t => t.NodeShare, t => t.SettledNodeShare);
    }

    /// <summary>
    /// The platform's part of every charge, by the node or template it came from.
    /// It stays in the company wallet, so there is nothing to settle.
    /// </summary>
    public async Task<List<EarningsRow>> GetPlatformEarningsAsync(StatsPeriod period, DateTime from, TimeZoneInfo timeZone)
    {
        var nodes = (await _dataStore.GetAllNodesAsync()).ToDictionary(n => n.Id, n => n.Name);
        var totals = await _ledger.GetAllTotalsAsync(period, from, timeZone);
        return await ToEarningsRowsAsync(totals, nodes, t => t.Cost - t.NodeShare, _ => 0m);
    }

    private async Task<List<EarningsRow>> ToEarningsRowsAsync(
        List<ChargeTotal> totals, Dictionary<string, string> nodes,
        Func<ChargeTotal, decimal> earned, Func<ChargeTotal, decimal> settled)
    {
        var vms = await _dataStore.GetVmLabelsAsync(
            totals.Where(t => t.Kind == UsageKind.TemplateFee).Select(t => t.VmId));

        return totals
            .GroupBy(t => t.Kind == UsageKind.TemplateFee
                ? (t.Start, Source: "Template", Id: vms.GetValueOrDefault(t.VmId)?.TemplateId ?? "")
                : (t.Start, Source: "Node", Id: t.NodeId))
            .Select(g =>
            {
                decimal Share(ChargeTotal t) => ShareOf(earned(t), t.Cost);
                var isNode = g.Key.Source == "Node";
                var usage = g.Where(t => t.Kind != UsageKind.Relay).ToList();
                return new EarningsRow
                {
                    Start = g.Key.Start,
                    Source = g.Key.Source,
                    SourceId = g.Key.Id,
                    SourceName = isNode
                        ? nodes.GetValueOrDefault(g.Key.Id)
                        : vms.GetValueOrDefault(g.First().VmId)?.TemplateName,
                    Total = g.Sum(earned),
                    Settled = g.Sum(settled),
                    Resources = Add(usage.Select(t => t.Split.Times(Share(t)))),
                    Relay = g.Except(usage).Sum(earned),
                    Unspecified = isNode ? usage.Sum(t => (t.Cost - t.Split.Total) * Share(t)) : 0m
                };
            })
            .OrderBy(r => r.Start).ThenByDescending(r => r.Total)
            .ToList();
    }

    /// <summary>The transactions that added earnings for a wallet, newest first. After the platform fee.</summary>
    public async Task<List<TransactionRow>> GetEarningsTransactionsAsync(string wallet, DateTime from)
    {
        var nodes = await GetNodesOfAsync(wallet);
        return (await _ledger.GetPayeeTransactionsAsync(Spellings(wallet), nodes.Keys, from))
            .Select(ToRow)
            .ToList();
    }

    private static TransactionRow ToRow(TransactionTotal transaction)
    {
        static decimal Share(KindTotal k) => ShareOf(k.NodeShare, k.Cost);
        var fees = transaction.Kinds.Where(k => k.Kind == UsageKind.TemplateFee).ToList();
        var relay = transaction.Kinds.Where(k => k.Kind == UsageKind.Relay).ToList();
        var usage = transaction.Kinds.Except(fees).Except(relay).ToList();
        return new TransactionRow
        {
            TxHash = transaction.TxHash,
            SentAt = transaction.SentAt,
            LastChargeAt = transaction.LastChargeAt,
            Total = transaction.Kinds.Sum(k => k.Cost * Share(k)),
            PlatformFee = transaction.Kinds.Sum(k => k.Cost - k.NodeShare),
            Resources = Add(usage.Select(k => k.Split.Times(Share(k)))),
            TemplateFees = fees.Sum(k => k.Cost * Share(k)),
            Relay = relay.Sum(k => k.Cost * Share(k)),
            Unspecified = usage.Sum(k => (k.Cost - k.Split.Total) * Share(k))
        };
    }

    /// <summary>Names of the wallet's nodes, by node id.</summary>
    private async Task<Dictionary<string, string>> GetNodesOfAsync(string wallet) =>
        (await _dataStore.GetAllNodesAsync())
            .Where(n => string.Equals(n.WalletAddress, wallet, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(n => n.Id, n => n.Name);

    /// <summary>The ways a wallet address is written in the ledger.</summary>
    private static string[] Spellings(string wallet) =>
        [wallet, wallet.ToLowerInvariant(), wallet.ConvertToEthereumChecksumAddress()];

    /// <summary>What somebody gets of a cost, as a fraction. Each part shrinks as the whole did.</summary>
    private static decimal ShareOf(decimal share, decimal cost) => cost == 0m ? 0m : share / cost;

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
