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
        var nodes = await GetNodesOfAsync(wallet);
        var totals = await _ledger.GetPayeeTotalsAsync(Spellings(wallet), nodes.Keys, period, from, timeZone);
        var vms = await _dataStore.GetVmLabelsAsync(
            totals.Where(t => t.Kind == UsageKind.TemplateFee).Select(t => t.VmId));

        return totals
            .GroupBy(t => t.Kind == UsageKind.TemplateFee
                ? (t.Start, Source: "Template", Id: vms.GetValueOrDefault(t.VmId)?.TemplateId ?? "")
                : (t.Start, Source: "Node", Id: t.NodeId))
            .Select(g =>
            {
                static decimal Share(ChargeTotal t) => ShareOf(t.NodeShare, t.Cost);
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

    /// <summary>The transactions that took money from a tenant's deposit, newest first. The full price, platform fee included.</summary>
    public async Task<List<TransactionRow>> GetSpendingTransactionsAsync(string userId, DateTime from) =>
        (await _ledger.GetUserTransactionsAsync(userId, from))
            .Select(t => ToRow(t, _ => 1m))
            .ToList();

    /// <summary>The transactions that paid a wallet, newest first. After the platform fee.</summary>
    public async Task<List<TransactionRow>> GetEarningsTransactionsAsync(string wallet, DateTime from)
    {
        var nodes = await GetNodesOfAsync(wallet);
        return (await _ledger.GetPayeeTransactionsAsync(Spellings(wallet), nodes.Keys, from))
            .Select(t => ToRow(t, k => ShareOf(k.NodeShare, k.Cost)))
            .ToList();
    }

    /// <param name="share">The part of a kind's cost that the reader paid or received.</param>
    private static TransactionRow ToRow(TransactionTotal transaction, Func<KindTotal, decimal> share)
    {
        var fees = transaction.Kinds.Where(k => k.Kind == UsageKind.TemplateFee).ToList();
        var usage = transaction.Kinds.Except(fees).ToList();
        return new TransactionRow
        {
            TxHash = transaction.TxHash,
            SentAt = transaction.SentAt,
            LastChargeAt = transaction.LastChargeAt,
            Total = transaction.Kinds.Sum(k => k.Cost * share(k)),
            PlatformFee = transaction.Kinds.Sum(k => k.Cost - k.NodeShare),
            Resources = Add(usage.Select(k => k.Split.Times(share(k)))),
            TemplateFees = fees.Sum(k => k.Cost * share(k)),
            Unspecified = usage.Sum(k => (k.Cost - k.Split.Total) * share(k))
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

    /// <summary>What is left of a cost after the platform fee, as a fraction. Each part shrinks as the whole did.</summary>
    private static decimal ShareOf(decimal nodeShare, decimal cost) => cost == 0m ? 0m : nodeShare / cost;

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
