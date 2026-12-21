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
