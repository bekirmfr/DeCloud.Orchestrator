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
    /// What a wallet holds in the old escrow contract, in USDC. Needed to carry
    /// balances from before credits over.
    /// </summary>
    Task<decimal> GetEscrowBalanceAsync(string walletAddress);

    /// <summary>
    /// Get current block number
    /// </summary>
    Task<long> GetCurrentBlockAsync();

    /// <summary>
    /// USDC transfers into the company wallet in these blocks (both included),
    /// oldest first, without the company's own money: what comes out of the old
    /// escrow contract buys nothing. Throws when the chain cannot be read: a missed purchase
    /// must not look like "none".
    /// </summary>
    Task<List<UsdcTransfer>> GetCreditPurchasesAsync(long fromBlock, long toBlock);

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT TRANSACTIONS
    // Signing and sending are separate so the transaction can be stored in between.
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Sign a transaction that adds these earnings to the payout contract, without
    /// sending it. Throws if the contract would reject it.
    /// </summary>
    Task<SignedSettlement> SignSettlementAsync(IReadOnlyCollection<SettlementLine> lines);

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

    // ═══════════════════════════════════════════════════════════════════════════
    // THE PAYOUT CONTRACT
    // ═══════════════════════════════════════════════════════════════════════════

    /// <summary>The payout contract and the money behind it, as of the newest block that is RequiredConfirmations deep.</summary>
    Task<PayoutContractState> GetPayoutContractStateAsync();

    /// <summary>What a payee has earned in the payout contract at a block, in USDC: withdrawn and waiting included, called off excluded.</summary>
    Task<decimal> GetEarnedAsync(string payeeWallet, ulong block);

    /// <summary>When an emergency stop ended this round of the payout contract.</summary>
    Task<DateTime> GetEmergencyStopTimeAsync(long round, ulong block);
}
