using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using Orchestrator.Models;
using Orchestrator.Models.Payment;

namespace Orchestrator.Persistence;

/// <summary>
/// Credits added to users (creditEntries) and how far the chain has been read
/// for purchases (creditState). Always read from MongoDB, like the usage ledger.
/// A user's credit is never stored: it is what was added minus what was charged.
/// </summary>
public sealed class CreditLedger
{
    private const string StateId = "purchases";

    private readonly IMongoCollection<CreditEntry>? _entries;
    private readonly IMongoCollection<UsageRecord>? _charges;
    private readonly IMongoCollection<CreditState>? _state;
    private volatile bool _open;

    public CreditLedger(IMongoDatabase? database)
    {
        _entries = database?.GetCollection<CreditEntry>("creditEntries");
        _charges = database?.GetCollection<UsageRecord>("usageRecords");
        _state = database?.GetCollection<CreditState>("creditState");

        _entries?.Indexes.CreateOne(new CreateIndexModel<CreditEntry>(
            Builders<CreditEntry>.IndexKeys.Ascending(e => e.UserId),
            new CreateIndexOptions { Name = "idx_user" }));
    }

    // Fail closed: without a database nobody has credits.
    private static InvalidOperationException NoDatabase() => new("Credits need MongoDB, which is not configured.");
    private IMongoCollection<CreditEntry> Entries => _entries ?? throw NoDatabase();
    private IMongoCollection<UsageRecord> Charges => _charges ?? throw NoDatabase();
    private IMongoCollection<CreditState> State => _state ?? throw NoDatabase();

    /// <summary>Record an entry. Returns false when it was recorded before.</summary>
    public async Task<bool> AddAsync(CreditEntry entry)
    {
        try
        {
            await Entries.InsertOneAsync(entry);
            return true;
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            return false;
        }
    }

    /// <summary>
    /// Give the user credits for something they did. They only pay DeCloud's own nodes.
    /// Returns false when this reward was given before.
    /// </summary>
    /// <param name="rewardId">Begins with "earned:". The same reward always has the same one.</param>
    /// <param name="text">What it is for, as the user reads it.</param>
    public Task<bool> AddEarnedAsync(string userId, string rewardId, decimal amount, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);
        if (!rewardId.StartsWith("earned:", StringComparison.Ordinal))
            throw new ArgumentException("A reward's id begins with \"earned:\"", nameof(rewardId));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(amount);

        return AddAsync(new CreditEntry
        {
            Id = rewardId,
            Kind = CreditEntryKind.Earned,
            UserId = userId,
            Amount = amount,
            Text = text,
        });
    }

    public Task<bool> HasEntryAsync(string entryId) => Entries.Find(e => e.Id == entryId).AnyAsync();

    /// <summary>What all users together earned since then.</summary>
    public Task<decimal> GetEarnedSinceAsync(DateTime sinceUtc) =>
        SumAsync(Entries.Aggregate().Match(e => e.Kind == CreditEntryKind.Earned && e.CreatedAt >= sinceUtc),
            nameof(CreditEntry.Amount));

    /// <summary>Every time credits were added to the user, newest first.</summary>
    public Task<List<CreditEntry>> GetEntriesAsync(string userId) =>
        Entries.Find(e => e.UserId == userId).SortByDescending(e => e.CreatedAt).ToListAsync();

    /// <summary>
    /// What the user can still spend: credits added minus everything charged.
    /// Throws until the books are open: "we don't know" must not be read as "no credit".
    /// </summary>
    public async Task<Credit> GetCreditAsync(string userId)
    {
        await RequireOpenAsync();
        var entries = Entries.Aggregate().Match(e => e.UserId == userId);
        // What was added is read last: a purchase in between must not look like an overdraft.
        var charged = await GetChargedAsync(userId);
        var byOthers = await SumAsync(
            Charges.Aggregate().Match(r => r.UserId == userId).Match(ToOthers), nameof(UsageRecord.TotalCost));
        var earned = await SumAsync(entries.Match(e => e.Kind == CreditEntryKind.Earned), nameof(CreditEntry.Amount));
        var added = await SumAsync(entries, nameof(CreditEntry.Amount));
        return Credit.Of(added, earned, charged, byOthers);
    }

    /// <summary>Charges that somebody else than DeCloud is paid. Old ones don't say, so they count as such.</summary>
    private static readonly FilterDefinition<UsageRecord> ToOthers =
        Builders<UsageRecord>.Filter.Ne(r => r.ByOwnNode, true);

    /// <summary>
    /// The books are open once the chain is being read, which is when the first scanned block
    /// is recorded. Before that every user would seem to have no credit, and their VMs would
    /// be stopped.
    /// </summary>
    private async Task RequireOpenAsync()
    {
        if (_open) return;
        if (await GetScannedBlockAsync() == null)
            throw new InvalidOperationException(
                "Credits are not known yet: purchases have not been read from the chain. " +
                "This needs Payment:CompanyWalletAddress and a chain that can be read.");
        _open = true;
    }

    /// <summary>Everything ever charged to the user.</summary>
    public Task<decimal> GetChargedAsync(string userId) =>
        SumAsync(Charges.Aggregate().Match(r => r.UserId == userId), nameof(UsageRecord.TotalCost));

    // ── Reading the chain ───────────────────────────────────────────────────

    /// <summary>The last block whose purchases are recorded, or null before the first scan.</summary>
    public async Task<long?> GetScannedBlockAsync() =>
        (await State.Find(s => s.Id == StateId).FirstOrDefaultAsync())?.ScannedBlock;

    public Task SetScannedBlockAsync(long block) =>
        State.ReplaceOneAsync(s => s.Id == StateId,
            new CreditState { Id = StateId, ScannedBlock = block, UpdatedAt = DateTime.UtcNow },
            new ReplaceOptions { IsUpsert = true });

    // ── The books ───────────────────────────────────────────────────────────

    public async Task<BooksCheck> CheckAsync()
    {
        await RequireOpenAsync();
        var added = await SumsByAsync(Entries.Aggregate(),
            nameof(CreditEntry.UserId), nameof(CreditEntry.Amount));
        var charged = await SumsByAsync(Charges.Aggregate(),
            nameof(UsageRecord.UserId), nameof(UsageRecord.TotalCost));

        var earned = await SumsByAsync(Entries.Aggregate().Match(e => e.Kind == CreditEntryKind.Earned),
            nameof(CreditEntry.UserId), nameof(CreditEntry.Amount));
        var byOthers = earned.Count == 0 ? [] : await SumsByAsync(Charges.Aggregate().Match(ToOthers),
            nameof(UsageRecord.UserId), nameof(UsageRecord.TotalCost));

        var overdrawn = charged
            .Select(c => KeyValuePair.Create(c.Key, BooksCheck.InUsdcUnits(c.Value - added.GetValueOrDefault(c.Key))))
            .Where(c => c.Value > 0m)
            .OrderByDescending(c => c.Value)
            .ToList();

        return new BooksCheck(
            CheckedAt: DateTime.UtcNow,
            CreditsAdded: added.Values.Sum(),
            Charged: charged.Values.Sum(),
            PayeeShare: await SumAsync(Charges.Aggregate(), nameof(UsageRecord.NodeShare)),
            PlatformFee: await SumAsync(Charges.Aggregate(), nameof(UsageRecord.PlatformFee)),
            OwedToPayees: await SumAsync(Charges.Aggregate().Match(r => !r.SettledOnChain), nameof(UsageRecord.NodeShare)),
            EarnedAdded: earned.Values.Sum(),
            EarnedOutstanding: earned.Sum(e => Credit.Of(
                added.GetValueOrDefault(e.Key), e.Value, charged.GetValueOrDefault(e.Key), byOthers.GetValueOrDefault(e.Key)).OwnNodesOnly),
            Overdrawn: overdrawn);
    }

    private static async Task<decimal> SumAsync<T>(IAggregateFluent<T> rows, string field)
    {
        var sum = await rows
            .Group(new BsonDocument { { "_id", BsonNull.Value }, { "total", new BsonDocument("$sum", "$" + field) } })
            .FirstOrDefaultAsync();
        return sum?["total"].ToDecimal() ?? 0m;
    }

    private static async Task<Dictionary<string, decimal>> SumsByAsync<T>(IAggregateFluent<T> rows, string key, string field)
    {
        var sums = await rows
            .Group(new BsonDocument { { "_id", "$" + key }, { "total", new BsonDocument("$sum", "$" + field) } })
            .ToListAsync();
        return sums.ToDictionary(s => s["_id"].IsBsonNull ? "" : s["_id"].AsString, s => s["total"].ToDecimal());
    }

    [BsonIgnoreExtraElements]
    private sealed class CreditState
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public long ScannedBlock { get; set; }
        public DateTime UpdatedAt { get; set; }
    }
}
