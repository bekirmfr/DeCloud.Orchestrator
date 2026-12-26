using MongoDB.Bson;
using MongoDB.Driver;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Services.Settlement;

namespace Orchestrator.Persistence;

/// <summary>
/// The ledger: every charge (usageRecords) and every settlement transaction
/// (settlements). Always read from MongoDB, never from a copy in memory, so a
/// charge cannot drop out of balances or settlement because it got old or
/// because the orchestrator restarted.
///
/// A charge is in one of three states:
///   owed      SettledOnChain = false, no SettlementTxHash
///   reserved  SettledOnChain = false, SettlementTxHash = the transaction that may pay it
///   settled   SettledOnChain = true,  SettlementTxHash = the transaction that settled it
///
/// Settled means that the payee's share was added to their earnings in the payout
/// contract, from where they withdraw it themselves after 24 hours. An emergency stop
/// within those 24 hours makes it owed again.
/// </summary>
public sealed class UsageLedger
{
    private readonly IMongoCollection<UsageRecord>? _records;
    private readonly IMongoCollection<OnChainSettlement>? _settlements;

    private static readonly FilterDefinitionBuilder<UsageRecord> Where = Builders<UsageRecord>.Filter;

    public UsageLedger(IMongoDatabase? database)
    {
        _records = database?.GetCollection<UsageRecord>("usageRecords");
        _settlements = database?.GetCollection<OnChainSettlement>("settlements");
    }

    // Fail closed: without a database there is nowhere to keep what is owed.
    private IMongoCollection<UsageRecord> Records =>
        _records ?? throw new InvalidOperationException("Billing needs MongoDB, which is not configured.");
    private IMongoCollection<OnChainSettlement> Settlements =>
        _settlements ?? throw new InvalidOperationException("Billing needs MongoDB, which is not configured.");

    // ── Charges ─────────────────────────────────────────────────────────────

    public Task AddAsync(UsageRecord charge) => Records.InsertOneAsync(charge);

    /// <summary>What the user owes: everything not settled, however old.</summary>
    public async Task<decimal> GetUnpaidAsync(string userId)
    {
        var sum = await Records.Aggregate()
            .Match(r => r.UserId == userId && !r.SettledOnChain)
            .Group(new BsonDocument
            {
                { "_id", BsonNull.Value },
                { "total", new BsonDocument("$sum", "$" + nameof(UsageRecord.TotalCost)) }
            })
            .FirstOrDefaultAsync();
        return sum?["total"].ToDecimal() ?? 0m;
    }

    /// <summary>A user's charges, newest first.</summary>
    public Task<List<UsageRecord>> GetHistoryAsync(string userId, string? vmId, int skip, int take)
    {
        var filter = Where.Eq(r => r.UserId, userId);
        if (!string.IsNullOrEmpty(vmId)) filter &= Where.Eq(r => r.VmId, vmId);

        return Records.Find(filter).SortByDescending(r => r.CreatedAt).Skip(skip).Limit(take).ToListAsync();
    }

    /// <summary>The operator's share of a node's charges, split into not yet settled and settled.</summary>
    public async Task<NodeEarnings> GetNodeEarningsAsync(string nodeId)
    {
        var sums = await Records.Aggregate()
            .Match(r => r.NodeId == nodeId)
            .Group(new BsonDocument
            {
                { "_id", "$" + nameof(UsageRecord.SettledOnChain) },
                { "total", new BsonDocument("$sum", "$" + nameof(UsageRecord.NodeShare)) }
            })
            .ToListAsync();

        decimal Total(bool settled) =>
            sums.FirstOrDefault(s => s["_id"].AsBoolean == settled)?["total"].ToDecimal() ?? 0m;
        return new NodeEarnings(Pending: Total(false), Settled: Total(true));
    }

    // ── Statistics ──────────────────────────────────────────────────────────

    /// <summary>A user's charges since <paramref name="from"/>, added up per period, VM and kind.</summary>
    public Task<List<ChargeTotal>> GetUserTotalsAsync(
        string userId, StatsPeriod period, DateTime from, TimeZoneInfo timeZone) =>
        GetTotalsAsync(Where.Eq(r => r.UserId, userId), period, from, timeZone);

    /// <summary>
    /// The same for charges owed or paid to a wallet: those that name it as the
    /// payee, and those of its nodes that name nobody yet (not settled, or
    /// settled before the payee was recorded).
    /// </summary>
    public Task<List<ChargeTotal>> GetPayeeTotalsAsync(
        IEnumerable<string> walletSpellings, IEnumerable<string> nodeIds,
        StatsPeriod period, DateTime from, TimeZoneInfo timeZone) =>
        GetTotalsAsync(PaidTo(walletSpellings, nodeIds), period, from, timeZone);

    private static FilterDefinition<UsageRecord> PaidTo(
        IEnumerable<string> walletSpellings, IEnumerable<string> nodeIds) =>
        Where.In(r => r.PayeeWallet, walletSpellings)
            | (Where.Eq(r => r.PayeeWallet, null) & Where.In(r => r.NodeId, nodeIds));

    private async Task<List<ChargeTotal>> GetTotalsAsync(
        FilterDefinition<UsageRecord> filter, StatsPeriod period, DateTime from, TimeZoneInfo timeZone)
    {
        var truncate = new BsonDocument
        {
            { "date", "$" + nameof(UsageRecord.CreatedAt) },
            { "unit", period.ToString().ToLowerInvariant() },
            { "timezone", timeZone.Id }
        };
        if (period == StatsPeriod.Week) truncate.Add("startOfWeek", "monday");

        var rows = await Records.Aggregate()
            .Match(filter & Where.Gte(r => r.CreatedAt, from))
            .Group(new BsonDocument
            {
                { "_id", new BsonDocument
                    {
                        { "start", new BsonDocument("$dateTrunc", truncate) },
                        { "kind", "$" + nameof(UsageRecord.Kind) },
                        { "vm", "$" + nameof(UsageRecord.VmId) },
                        { "node", "$" + nameof(UsageRecord.NodeId) }
                    } },
                { "cost", SumOf(nameof(UsageRecord.TotalCost)) },
                { "share", SumOf(nameof(UsageRecord.NodeShare)) },
                { "settled", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray
                    { "$" + nameof(UsageRecord.SettledOnChain), "$" + nameof(UsageRecord.NodeShare), 0 })) }
            }.AddRange(SplitSums))
            .ToListAsync();

        return rows.Select(r => new ChargeTotal(
            Start: r["_id"]["start"].ToUniversalTime(),
            Kind: (UsageKind)r["_id"]["kind"].ToInt32(),
            VmId: r["_id"]["vm"].AsString,
            NodeId: r["_id"]["node"].AsString,
            Cost: r["cost"].ToDecimal(),
            NodeShare: r["share"].ToDecimal(),
            SettledNodeShare: r["settled"].ToDecimal(),
            Split: ReadSplit(r))).ToList();
    }

    private static BsonDocument SumOf(string field) => new("$sum", "$" + field);

    /// <summary>The six parts of the cost, added up per group; read back with <see cref="ReadSplit"/>.</summary>
    private static BsonDocument SplitSums => new()
    {
        { "cpu", SumOf(nameof(UsageRecord.CpuCost)) },
        { "memory", SumOf(nameof(UsageRecord.MemoryCost)) },
        { "storage", SumOf(nameof(UsageRecord.StorageCost)) },
        { "bandwidth", SumOf(nameof(UsageRecord.BandwidthCost)) },
        { "gpu", SumOf(nameof(UsageRecord.GpuCost)) },
        { "replication", SumOf(nameof(UsageRecord.ReplicationCost)) }
    };

    private static CostSplit ReadSplit(BsonValue group) => new()
    {
        Cpu = group["cpu"].ToDecimal(),
        Memory = group["memory"].ToDecimal(),
        Storage = group["storage"].ToDecimal(),
        Bandwidth = group["bandwidth"].ToDecimal(),
        Gpu = group["gpu"].ToDecimal(),
        Replication = group["replication"].ToDecimal()
    };

    /// <summary>The transactions since <paramref name="from"/> that settled a user's charges, newest first, with those charges added up per kind.</summary>
    public Task<List<TransactionTotal>> GetUserTransactionsAsync(string userId, DateTime from) =>
        GetTransactionsAsync(Where.Eq(r => r.UserId, userId), from);

    /// <summary>The same for the transactions that paid a wallet.</summary>
    public Task<List<TransactionTotal>> GetPayeeTransactionsAsync(
        IEnumerable<string> walletSpellings, IEnumerable<string> nodeIds, DateTime from) =>
        GetTransactionsAsync(PaidTo(walletSpellings, nodeIds), from);

    private async Task<List<TransactionTotal>> GetTransactionsAsync(
        FilterDefinition<UsageRecord> filter, DateTime from)
    {
        var rows = await Records.Aggregate()
            .Match(filter & Where.Eq(r => r.SettledOnChain, true) & Where.Nin(r => r.SettlementTxHash, [null, ""]))
            .Group(new BsonDocument
            {
                { "_id", new BsonDocument
                    {
                        { "tx", "$" + nameof(UsageRecord.SettlementTxHash) },
                        { "kind", "$" + nameof(UsageRecord.Kind) }
                    } },
                { "last", new BsonDocument("$max", "$" + nameof(UsageRecord.CreatedAt)) },
                { "cost", SumOf(nameof(UsageRecord.TotalCost)) },
                { "share", SumOf(nameof(UsageRecord.NodeShare)) }
            }.AddRange(SplitSums))
            .AppendStage<BsonDocument>(new BsonDocument("$group", new BsonDocument
            {
                { "_id", "$_id.tx" },
                { "last", new BsonDocument("$max", "$last") },
                { "kinds", new BsonDocument("$push", "$$ROOT") }
            }))
            .AppendStage<BsonDocument>(new BsonDocument("$lookup", new BsonDocument
            {
                { "from", Settlements.CollectionNamespace.CollectionName },
                { "localField", "_id" },
                { "foreignField", "_id" },
                { "pipeline", new BsonArray
                    { new BsonDocument("$project", new BsonDocument(nameof(OnChainSettlement.CreatedAt), 1)) } },
                { "as", "settlement" }
            }))
            .AppendStage<BsonDocument>(new BsonDocument("$set", new BsonDocument("sent",
                new BsonDocument("$ifNull", new BsonArray
                    { new BsonDocument("$first", "$settlement." + nameof(OnChainSettlement.CreatedAt)), BsonNull.Value }))))
            .AppendStage<BsonDocument>(new BsonDocument("$set", new BsonDocument("order",
                new BsonDocument("$ifNull", new BsonArray { "$sent", "$last" }))))
            .Match(new BsonDocument("order", new BsonDocument("$gte", from)))
            .Sort(new BsonDocument("order", -1))
            .ToListAsync();

        return rows.Select(r => new TransactionTotal(
            TxHash: r["_id"].AsString,
            SentAt: r["sent"].ToNullableUniversalTime(),
            LastChargeAt: r["last"].ToUniversalTime(),
            Kinds: r["kinds"].AsBsonArray.Select(k => new KindTotal(
                Kind: (UsageKind)k["_id"]["kind"].ToInt32(),
                Cost: k["cost"].ToDecimal(),
                NodeShare: k["share"].ToDecimal(),
                Split: ReadSplit(k))).ToList())).ToList();
    }

    // ── Settlement ──────────────────────────────────────────────────────────

    /// <summary>Charges that are owed and not part of a settlement in progress, oldest first.</summary>
    public Task<List<UsageRecord>> GetOwedAsync() =>
        Records.Find(r => !r.SettledOnChain && r.SettlementTxHash == null)
            .SortBy(r => r.CreatedAt)
            .ToListAsync();

    /// <summary>
    /// Tie the batches' charges to a transaction that has been signed but not
    /// sent, then store the transaction. Only once this returns may it be sent.
    /// If we stop halfway, the transaction is not stored, so it was never sent,
    /// and <see cref="ReleaseOrphansAsync"/> frees the charges.
    /// </summary>
    public async Task ReserveAsync(OnChainSettlement settlement)
    {
        foreach (var line in settlement.Lines)
        {
            var ids = line.UsageRecordIds;
            var result = await Records.UpdateManyAsync(
                r => ids.Contains(r.Id) && !r.SettledOnChain && r.SettlementTxHash == null,
                Builders<UsageRecord>.Update
                    .Set(r => r.SettlementTxHash, settlement.TxHash)
                    .Set(r => r.PayeeWallet, line.PayeeWallet));
            if (result.ModifiedCount != ids.Count)
                throw new InvalidOperationException(
                    $"Only {result.ModifiedCount} of {ids.Count} charges owed to {line.PayeeWallet} were still owed; settlement not sent.");
        }
        await Settlements.InsertOneAsync(settlement);
    }

    /// <summary>
    /// Record which lines the contract added: on the charges, then on the settlement.
    /// Safe to repeat: it first undoes what an earlier call recorded for the same
    /// transaction (the chain may have re-ordered it into another block with a
    /// different outcome).
    /// </summary>
    public async Task ApplyOutcomeAsync(OnChainSettlement settlement)
    {
        await Records.UpdateManyAsync(
            r => r.SettlementTxHash == settlement.TxHash && r.SettledOnChain,
            Builders<UsageRecord>.Update.Set(r => r.SettledOnChain, false));

        var payees = settlement.Lines.Where(l => l.Accepted).Select(l => l.PayeeWallet).ToList();
        await Records.UpdateManyAsync(
            Where.Eq(r => r.SettlementTxHash, settlement.TxHash) & Where.In(r => r.PayeeWallet, payees),
            Builders<UsageRecord>.Update.Set(r => r.SettledOnChain, true));

        settlement.UpdatedAt = DateTime.UtcNow;
        await Settlements.ReplaceOneAsync(s => s.TxHash == settlement.TxHash, settlement);
    }

    /// <summary>
    /// An emergency stop called the settlement off: what it added is owed again.
    /// Safe to repeat, so it also finishes a call that was cut short.
    /// </summary>
    public async Task CallOffAsync(OnChainSettlement settlement)
    {
        await Records.UpdateManyAsync(
            r => r.SettlementTxHash == settlement.TxHash,
            Builders<UsageRecord>.Update
                .Set(r => r.SettledOnChain, false)
                .Set(r => r.SettlementTxHash, null));
        await SetStatusAsync(settlement.TxHash, OnChainSettlementStatus.CalledOff);
    }

    /// <summary>Charges the transaction did not settle go back to owed.</summary>
    public async Task<long> ReleaseUnpaidAsync(string txHash)
    {
        var result = await Records.UpdateManyAsync(
            r => r.SettlementTxHash == txHash && !r.SettledOnChain,
            Builders<UsageRecord>.Update.Set(r => r.SettlementTxHash, null));
        return result.ModifiedCount;
    }

    /// <summary>Free charges reserved for a transaction that was never stored, and so never sent.</summary>
    public async Task ReleaseOrphansAsync()
    {
        var reservedFor = await (await Records.DistinctAsync<string>(
            nameof(UsageRecord.SettlementTxHash),
            Where.Eq(r => r.SettledOnChain, false) & Where.Ne(r => r.SettlementTxHash, null))).ToListAsync();

        foreach (var txHash in reservedFor)
        {
            if (!await Settlements.Find(s => s.TxHash == txHash).AnyAsync())
                await ReleaseUnpaidAsync(txHash);
        }
    }

    /// <summary>Settlements still waiting for the chain, in the order they were sent.</summary>
    public Task<List<OnChainSettlement>> GetOpenSettlementsAsync() =>
        Settlements.Find(s => s.Status == OnChainSettlementStatus.Sent || s.Status == OnChainSettlementStatus.Mined)
            .SortBy(s => s.Nonce)
            .ToListAsync();

    /// <summary>
    /// Final settlements that added earnings before the contract's current round. An
    /// emergency stop came after them; whether it still caught them is a matter of time.
    /// </summary>
    public Task<List<OnChainSettlement>> GetSettlementsBeforeRoundAsync(string contract, long round) =>
        Settlements.Find(s => s.Contract == contract
                && s.Status == OnChainSettlementStatus.Confirmed && s.AddedAt != null && s.Round < round)
            .ToListAsync();

    /// <summary>What we added to the payout contract, per payee, according to our settlements.</summary>
    public async Task<Dictionary<string, PayeeBooks>> GetPayeeBooksAsync(string contract)
    {
        const string line = "$Batches.";
        var amount = line + nameof(SettlementLine.Amount);
        var rows = await Settlements.Aggregate()
            .Match(s => s.Contract == contract && s.AddedAt != null
                && (s.Status == OnChainSettlementStatus.Mined
                    || s.Status == OnChainSettlementStatus.Confirmed
                    || s.Status == OnChainSettlementStatus.CalledOff))
            .AppendStage<BsonDocument>(new BsonDocument("$unwind", "$Batches"))
            .AppendStage<BsonDocument>(new BsonDocument("$match",
                new BsonDocument("Batches." + nameof(SettlementLine.Accepted), true)))
            .AppendStage<BsonDocument>(new BsonDocument("$group", new BsonDocument
            {
                { "_id", line + nameof(SettlementLine.PayeeWallet) },
                { "added", new BsonDocument("$sum", amount) },
                { "earned", new BsonDocument("$sum", new BsonDocument("$cond", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray
                            { "$" + nameof(OnChainSettlement.Status), (int)OnChainSettlementStatus.CalledOff }),
                        0,
                        amount
                    })) },
                // What was called off no longer waits.
                { "last", new BsonDocument("$max", new BsonDocument("$cond", new BsonArray
                    {
                        new BsonDocument("$eq", new BsonArray
                            { "$" + nameof(OnChainSettlement.Status), (int)OnChainSettlementStatus.CalledOff }),
                        BsonNull.Value,
                        "$" + nameof(OnChainSettlement.AddedAt)
                    })) }
            }))
            .ToListAsync();

        return rows.Select(r => new PayeeBooks(
                r["_id"].AsString, r["earned"].ToDecimal(), r["added"].ToDecimal(),
                r["last"].ToNullableUniversalTime()))
            .ToDictionary(b => b.PayeeWallet);
    }

    /// <summary>What payees have earned that is not settled, or only in a settlement still under way.</summary>
    public async Task<decimal> GetUnsettledShareAsync()
    {
        var sum = await Records.Aggregate()
            .Match(r => !r.SettledOnChain)
            .Group(new BsonDocument
            {
                { "_id", BsonNull.Value },
                { "total", SumOf(nameof(UsageRecord.NodeShare)) }
            })
            .FirstOrDefaultAsync();
        return sum?["total"].ToDecimal() ?? 0m;
    }

    public Task SetStatusAsync(string txHash, OnChainSettlementStatus status, string? blockHash = null) =>
        Settlements.UpdateOneAsync(
            s => s.TxHash == txHash,
            Builders<OnChainSettlement>.Update
                .Set(s => s.Status, status)
                .Set(s => s.BlockHash, blockHash)
                .Set(s => s.UpdatedAt, DateTime.UtcNow));
}
