using MongoDB.Bson;
using MongoDB.Driver;
using Orchestrator.Models;

namespace Orchestrator.Persistence;

/// <summary>
/// Brings "usageRecords" rows written before UsageKind existed to the current
/// shape: amounts as Decimal128 instead of strings, a Kind on every row, and a
/// template fee's author wallet in PayeeWallet instead of NodeId.
///
/// Old compute rows get no cost split. It was never recorded, and a guess would
/// look like a fact.
///
/// Safe to run on every start: each row is changed in one atomic update, and
/// only rows still in the old shape are touched. Before the first change the
/// whole collection is copied to <see cref="BackupCollection"/>, which is never
/// overwritten.
/// </summary>
public static class UsageLedgerMigration
{
    public const string BackupCollection = "usageRecords_before_kind";

    public static async Task RunAsync(IMongoDatabase database, ILogger logger, CancellationToken ct = default)
    {
        var records = database.GetCollection<BsonDocument>("usageRecords");
        var oldShape = Builders<BsonDocument>.Filter.Exists(nameof(UsageRecord.Kind), false);

        var pending = await records.CountDocumentsAsync(oldShape, cancellationToken: ct);
        if (pending == 0) return;

        // $out swaps the finished copy in atomically, so a backup that exists is complete.
        var names = await (await database.ListCollectionNamesAsync(cancellationToken: ct)).ToListAsync(ct);
        if (!names.Contains(BackupCollection))
        {
            await records.Aggregate<BsonDocument>(
                new BsonDocument[] { new("$out", BackupCollection) }, cancellationToken: ct).ToListAsync(ct);
        }

        // Node IDs are UUIDs, so a wallet address in NodeId marks a template fee.
        var isTemplateFee = new BsonDocument("$regexMatch", new BsonDocument
        {
            { "input", "$NodeId" },
            { "regex", "^0x[0-9a-fA-F]{40}$" }
        });

        var update = new BsonDocument("$set", new BsonDocument
        {
            { nameof(UsageRecord.TotalCost), new BsonDocument("$toDecimal", "$TotalCost") },
            { nameof(UsageRecord.NodeShare), new BsonDocument("$toDecimal", "$NodeShare") },
            { nameof(UsageRecord.PlatformFee), new BsonDocument("$toDecimal", "$PlatformFee") },
            { nameof(UsageRecord.Kind), Cond(isTemplateFee, (int)UsageKind.TemplateFee, (int)UsageKind.Compute) },
            { nameof(UsageRecord.PayeeWallet), Cond(isTemplateFee, "$NodeId", BsonNull.Value) },
            { nameof(UsageRecord.NodeId), Cond(isTemplateFee, "", "$NodeId") }
        });

        var result = await records.UpdateManyAsync(
            oldShape,
            Builders<BsonDocument>.Update.Pipeline(new BsonDocument[] { update }),
            cancellationToken: ct);

        logger.LogInformation(
            "Usage ledger migrated: {Count} rows brought to the current shape (copy of the old rows: {Backup})",
            result.ModifiedCount, BackupCollection);
    }

    private static BsonDocument Cond(BsonValue condition, BsonValue then, BsonValue otherwise) =>
        new("$cond", new BsonArray { condition, then, otherwise });
}
