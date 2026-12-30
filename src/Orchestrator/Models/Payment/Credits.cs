using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;

namespace Orchestrator.Models.Payment;

/// <summary>Stored as a number: never renumber.</summary>
public enum CreditEntryKind
{
    /// <summary>
    /// What a user had when credits were introduced in December 2026: their balance
    /// in the old escrow contract. No new ones are made.
    /// </summary>
    Opening = 1,
    /// <summary>USDC sent to the company wallet.</summary>
    Purchase = 2
}

/// <summary>
/// Credits added to a user (Mongo collection "creditEntries"). Credits are a
/// prepayment for DeCloud services: they are used up by charges and are never
/// paid out or moved to another user.
///
/// Together with the charges this is the whole book. Every row is written on
/// two sides: a purchase raises the company's money and the user's credit by
/// the same amount, and a charge (<see cref="UsageRecord"/>) lowers the credit
/// by exactly what it adds to the payee and to the platform fee.
/// </summary>
[BsonIgnoreExtraElements]
public class CreditEntry
{
    /// <summary>
    /// "{txHash}:{logIndex}" for a purchase, "opening:{userId}" for an opening
    /// balance. Recording the same transfer twice is therefore impossible.
    /// </summary>
    [BsonId]
    public string Id { get; set; } = string.Empty;

    public CreditEntryKind Kind { get; set; }

    /// <summary>
    /// The user the credits belong to. A user's id is their wallet address, so a
    /// purchase belongs to the sending wallet even before it first signs in.
    /// </summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>The wallet the USDC came from, lower case.</summary>
    public string Wallet { get; set; } = string.Empty;

    [BsonRepresentation(BsonType.Decimal128)]
    public decimal Amount { get; set; }

    public string? TxHash { get; set; }
    public long BlockNumber { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>An entry as its owner sees it.</summary>
/// <param name="TxHash">The payment on the chain; null for a balance carried over.</param>
public record CreditRow(DateTime At, decimal Credits, string? TxHash)
{
    public static CreditRow From(CreditEntry entry) => new(entry.CreatedAt, entry.Amount, entry.TxHash);
}

/// <summary>A USDC transfer into the company wallet, as the token contract recorded it.</summary>
public record UsdcTransfer(string TxHash, long LogIndex, long BlockNumber, string From, decimal Amount);

/// <summary>
/// The books at one moment. It only reports: correcting a difference means
/// crediting or charging somebody, which a person must decide.
/// </summary>
public record BooksCheck(
    DateTime CheckedAt,
    /// <summary>Credits ever added to users.</summary>
    decimal CreditsAdded,
    /// <summary>Everything ever charged.</summary>
    decimal Charged,
    /// <summary>The part of the charges that belongs to payees.</summary>
    decimal PayeeShare,
    /// <summary>The part of the charges that is the platform fee.</summary>
    decimal PlatformFee,
    /// <summary>Payee share not paid out yet.</summary>
    decimal OwedToPayees,
    /// <summary>Users whose charges exceed their credits, with the shortfall.</summary>
    List<KeyValuePair<string, decimal>> Overdrawn)
{
    /// <summary>Credits users can still spend.</summary>
    public decimal CreditsOutstanding => CreditsAdded - Charged;

    /// <summary>0 when every charge was split completely between payee and fee.</summary>
    public decimal SplitDifference => InUsdcUnits(Charged - PayeeShare - PlatformFee);

    public bool Balanced => SplitDifference == 0m && Overdrawn.Count == 0;

    /// <summary>
    /// A difference in whole units of USDC, which has 6 decimals. Shares are stored with
    /// up to 28 digits, so sums of them can differ in the last digit without any money missing.
    /// </summary>
    public static decimal InUsdcUnits(decimal difference) => Math.Round(difference, 6);
}
