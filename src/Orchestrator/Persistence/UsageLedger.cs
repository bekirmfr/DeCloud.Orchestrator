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
///   settled   SettledOnChain = true,  SettlementTxHash = the transaction that paid it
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
        foreach (var batch in settlement.Batches)
        {
            var ids = batch.UsageRecordIds;
            var result = await Records.UpdateManyAsync(
                r => ids.Contains(r.Id) && !r.SettledOnChain && r.SettlementTxHash == null,
                Builders<UsageRecord>.Update
                    .Set(r => r.SettlementTxHash, settlement.TxHash)
                    .Set(r => r.PayeeWallet, batch.PayeeWallet));
            if (result.ModifiedCount != ids.Count)
                throw new InvalidOperationException(
                    $"Only {result.ModifiedCount} of {ids.Count} charges of VM {batch.VmId} were still owed; settlement not sent.");
        }
        await Settlements.InsertOneAsync(settlement);
    }

    /// <summary>
    /// Record what the transaction paid. Safe to repeat: it first undoes what an
    /// earlier call recorded for the same transaction (the chain may have
    /// re-ordered it into another block with a different outcome).
    /// </summary>
    public async Task ApplyPaymentsAsync(string txHash, IEnumerable<SettlementPayment> payments)
    {
        await Records.UpdateManyAsync(
            r => r.SettlementTxHash == txHash && r.SettledOnChain,
            Builders<UsageRecord>.Update.Set(r => r.SettledOnChain, false));

        foreach (var paid in payments)
        {
            // The contract decides the fee, so the split is taken from what it did.
            var feeRatio = paid.PlatformFee / paid.Batch.Amount;
            var fee = new BsonDocument("$multiply",
                new BsonArray { "$" + nameof(UsageRecord.TotalCost), new BsonDecimal128(feeRatio) });

            await Records.UpdateManyAsync(
                Where.Eq(r => r.SettlementTxHash, txHash)
                    & Where.Eq(r => r.VmId, paid.Batch.VmId)
                    & Where.Eq(r => r.UserId, paid.Batch.UserId)
                    & Where.Eq(r => r.PayeeWallet, paid.Batch.PayeeWallet),
                Builders<UsageRecord>.Update.Pipeline(new BsonDocument[]
                {
                    new("$set", new BsonDocument
                    {
                        { nameof(UsageRecord.SettledOnChain), true },
                        { nameof(UsageRecord.PlatformFee), fee },
                        { nameof(UsageRecord.NodeShare), new BsonDocument("$subtract",
                            new BsonArray { "$" + nameof(UsageRecord.TotalCost), fee }) }
                    })
                }));
        }
    }

    /// <summary>Charges the transaction did not pay go back to owed.</summary>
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

    /// <summary>What the ledger says each transaction paid, per VM. All transactions, or only those without a stored settlement.</summary>
    public async Task<List<SettledLine>> GetSettledLinesAsync(bool onlyWithoutSettlement)
    {
        var query = Records.Aggregate()
            .Match(r => r.SettledOnChain)
            // One line of a transaction: a VM's charges to one payee. The amount
            // sent is their sum, cut to USDC's 6 decimals.
            .Group(new BsonDocument
            {
                { "_id", new BsonDocument
                    {
                        { "tx", "$" + nameof(UsageRecord.SettlementTxHash) },
                        { "vm", "$" + nameof(UsageRecord.VmId) },
                        { "payee", new BsonDocument("$ifNull", new BsonArray
                            { "$" + nameof(UsageRecord.PayeeWallet), "$" + nameof(UsageRecord.NodeId) }) }
                    } },
                { "amount", new BsonDocument("$sum", "$" + nameof(UsageRecord.TotalCost)) }
            })
            .AppendStage<BsonDocument>(new BsonDocument("$group", new BsonDocument
            {
                { "_id", new BsonDocument { { "tx", "$_id.tx" }, { "vm", "$_id.vm" } } },
                { "amount", new BsonDocument("$sum",
                    new BsonDocument("$trunc", new BsonArray { "$amount", 6 })) }
            }));

        if (onlyWithoutSettlement)
        {
            query = query
                .AppendStage<BsonDocument>(new BsonDocument("$lookup", new BsonDocument
                {
                    { "from", Settlements.CollectionNamespace.CollectionName },
                    { "localField", "_id.tx" },
                    { "foreignField", "_id" },
                    { "as", "settlement" }
                }))
                .AppendStage<BsonDocument>(new BsonDocument("$match",
                    new BsonDocument("settlement", new BsonArray())));
        }

        var rows = await query.ToListAsync();
        return rows.Select(r => new SettledLine(
            r["_id"].AsBsonDocument.GetValue("tx", BsonNull.Value) is BsonString tx ? tx.Value : "",
            r["_id"]["vm"].AsString,
            r["amount"].ToDecimal())).ToList();
    }

    /// <summary>Settlements still waiting for the chain, in the order they were sent.</summary>
    public Task<List<OnChainSettlement>> GetOpenSettlementsAsync() =>
        Settlements.Find(s => s.Status == OnChainSettlementStatus.Sent || s.Status == OnChainSettlementStatus.Mined)
            .SortBy(s => s.Nonce)
            .ToListAsync();

    public Task SetStatusAsync(string txHash, OnChainSettlementStatus status, string? blockHash = null) =>
        Settlements.UpdateOneAsync(
            s => s.TxHash == txHash,
            Builders<OnChainSettlement>.Update
                .Set(s => s.Status, status)
                .Set(s => s.BlockHash, blockHash)
                .Set(s => s.UpdatedAt, DateTime.UtcNow));
}
