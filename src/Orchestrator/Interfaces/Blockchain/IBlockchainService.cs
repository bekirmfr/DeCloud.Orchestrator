// src/Orchestrator/Interfaces/Blockchain/IBlockchainService.cs
// Interface for all blockchain interactions including settlement execution

using Orchestrator.Models;
using Orchestrator.Models.Payment;

namespace Orchestrator.Interfaces.Blockchain;

/// <summary>
/// Service for all blockchain interactions
/// Handles Web3 communication, contract calls, event queries, and settlement transactions
/// </summary>
public interface IBlockchainService
{
    // ═══════════════════════════════════════════════════════════════════════════
    // READ OPERATIONS (Stateless Queries)
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// What a wallet holds in the escrow contract, in USDC. For the company
    /// wallet this is the money settlements are paid from.
    /// </summary>
    Task<decimal> GetEscrowBalanceAsync(string walletAddress);

    /// <summary>
    /// Get current block number
    /// </summary>
    Task<long> GetCurrentBlockAsync();

    /// <summary>
    /// USDC transfers into the company wallet in these blocks (both included),
    /// oldest first. Throws when the chain cannot be read: a missed purchase
    /// must not look like "none".
    /// </summary>
    Task<List<UsdcTransfer>> GetCreditPurchasesAsync(long fromBlock, long toBlock);

    /// <summary>
    /// Share of each settled charge the escrow contract keeps for the platform
    /// (0.15 = 15%). Read from the contract, which is what enforces it.
    /// </summary>
    Task<decimal> GetPlatformFeeRatioAsync();

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT TRANSACTIONS
    // Signing and sending are separate so the transaction can be stored in between.
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Sign a transaction that pays these lines, without sending it. Throws if the
    /// contract would reject it. It only moves the amounts given: replicated
    /// storage is already priced in them, so the contract's own storage charge
    /// (settleCycle) must not be used on top.
    /// </summary>
    Task<SignedSettlement> SignSettlementAsync(IReadOnlyCollection<SettlementBatch> lines);

    /// <summary>
    /// Send a signed transaction. Sending the same one again is harmless. A
    /// refusal by the network is logged, not thrown: only the receipt or
    /// <see cref="IsNonceUsedUpAsync"/> tells what became of it.
    /// </summary>
    Task BroadcastAsync(string rawTransaction);

    /// <summary>What a settlement transaction did, or null when it is not in a block.</summary>
    Task<SettlementReceipt?> GetSettlementReceiptAsync(string txHash);

    /// <summary>
    /// True when a transaction with this nonce has been final for
    /// RequiredConfirmations blocks. Any other transaction with the same nonce
    /// can then never be mined.
    /// </summary>
    Task<bool> IsNonceUsedUpAsync(long nonce);

    /// <summary>
    /// Everything the escrow contract has ever settled, in USDC, as of the
    /// newest block that is RequiredConfirmations deep.
    /// </summary>
    Task<decimal> GetTotalSettledAsync();
}
