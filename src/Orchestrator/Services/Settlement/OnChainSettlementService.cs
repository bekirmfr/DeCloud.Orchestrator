using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;
using Orchestrator.Services.Blockchain;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Adds what payees earned to the payout contract, every SettlementInterval. No
/// money moves here: payees withdraw it themselves, 24 hours later, straight from
/// the company wallet.
///
/// A charge must count exactly once, even if the orchestrator stops halfway or
/// an RPC reply is lost. So for each transaction:
///   1. sign it, without sending
///   2. store it and tie the charges to its hash
///   3. send it
///   4. mark as settled only the lines its receipt says were added
///   5. once it is RequiredConfirmations deep, release the lines it skipped
/// Every run first finishes what earlier runs left open (steps 3 to 5), with the
/// same stored transaction, and sends nothing new while an old one is not mined.
/// Then it looks for an emergency stop, and compares the ledger with the contract,
/// before anything new is sent.
/// </summary>
public class OnChainSettlementService : BackgroundService
{
    // How long a run waits for a transaction to be mined. If it takes longer,
    // the next run picks it up.
    private static readonly TimeSpan MiningTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MiningPollInterval = TimeSpan.FromSeconds(2);

    private readonly ISettlementService _settlementService;
    private readonly IBlockchainService _blockchain;
    private readonly UsageLedger _ledger;
    private readonly LedgerCheckService _ledgerCheck;
    private readonly BooksCheckService _booksCheck;
    private readonly PaymentConfig _config;
    private readonly ILogger<OnChainSettlementService> _logger;

    public OnChainSettlementService(
        ISettlementService settlementService,
        IBlockchainService blockchain,
        UsageLedger ledger,
        LedgerCheckService ledgerCheck,
        BooksCheckService booksCheck,
        PaymentConfig config,
        ILogger<OnChainSettlementService> logger)
    {
        _settlementService = settlementService;
        _blockchain = blockchain;
        _ledger = ledger;
        _ledgerCheck = ledgerCheck;
        _booksCheck = booksCheck;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Automated Settlement Service started - interval: {Interval}, min amount per payee: {MinAmount} USDC",
            _config.SettlementInterval, _config.MinSettlementAmount);
        if (Contract == "")
            _logger.LogWarning("Payment:PayoutContractAddress is not set: nothing is settled, earnings stay owed until it is");

        await Task.Delay(_config.SettlementInitialDelay, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Settlement run failed; continuing at the next one");
            }

            await Task.Delay(_config.SettlementInterval, stoppingToken);
        }
    }

    /// <summary>The payout contract in one spelling; empty when there is none.</summary>
    private string Contract => _config.PayoutContractAddress.Trim().ToLowerInvariant();

    private async Task RunAsync(CancellationToken ct)
    {
        await _booksCheck.RunAsync();
        if (Contract == "") return;

        await _ledger.ReleaseOrphansAsync();

        foreach (var open in await _ledger.GetOpenSettlementsAsync())
        {
            if (open.Contract != Contract)
            {
                // Sent to a contract we no longer use, in the moment before the change. We
                // can't read its outcome here, so its charges stay reserved: rather paid
                // late, by hand, than twice.
                if (open.Status == OnChainSettlementStatus.Sent)
                    _logger.LogError(
                        "Settlement {TxHash} was sent to another contract and never finished; somebody must look at it", open.TxHash);
                continue;
            }

            if (!await AdvanceAsync(open))
            {
                _logger.LogWarning(
                    "Settlement {TxHash} from {CreatedAt:u} is still not mined; nothing new is sent until it is",
                    open.TxHash, open.CreatedAt);
                return;
            }
        }

        var state = await _blockchain.GetPayoutContractStateAsync();
        await CallOffStoppedAsync(state);
        var books = await _ledger.GetPayeeBooksAsync(Contract);
        await _ledgerCheck.RunAsync(state, books);

        if (!string.Equals(state.ServerKey, _config.OrchestratorWalletAddress, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "The payout contract does not accept our key (it has {ServerKey}): earnings stay owed until the company wallet sets it",
                state.ServerKey);
            return;
        }

        var lines = await ReadyLinesAsync(state, books);
        if (lines.Count == 0) return;
        _logger.LogInformation("Adding {Total} USDC of earnings for {Count} payees", lines.Sum(l => l.Amount), lines.Count);

        foreach (var chunk in lines.Chunk(_config.MaxSettlementsPerBatch))
        {
            ct.ThrowIfCancellationRequested();

            SignedSettlement signed;
            try
            {
                signed = await _blockchain.SignSettlementAsync(chunk);
            }
            catch (Exception ex)
            {
                // Nothing was stored or sent, so the charges are simply still owed.
                _logger.LogError(ex, "Could not prepare a settlement of {Count} lines", chunk.Length);
                continue;
            }

            var settlement = new OnChainSettlement
            {
                TxHash = signed.TxHash,
                RawTransaction = signed.RawTransaction,
                Nonce = signed.Nonce,
                Contract = Contract,
                Status = OnChainSettlementStatus.Sent,
                Lines = chunk.ToList()
            };
            await _ledger.ReserveAsync(settlement);
            await _blockchain.BroadcastAsync(settlement.RawTransaction);

            if (!await WaitUntilMinedAsync(settlement, ct))
            {
                _logger.LogWarning("Settlement {TxHash} was sent but not mined yet; the next run follows up", settlement.TxHash);
                return;
            }
        }
    }

    /// <summary>
    /// What is owed and would be accepted now. The contract skips a payee whose last
    /// earnings are still waiting, and one whose earnings are not what we think they
    /// are; asking anyway would only cost gas.
    /// </summary>
    private async Task<List<SettlementLine>> ReadyLinesAsync(
        PayoutContractState state, Dictionary<string, PayeeBooks> books)
    {
        var ready = new List<SettlementLine>();
        foreach (var line in await _settlementService.GetPendingSettlementsAsync())
        {
            var known = books.GetValueOrDefault(line.PayeeWallet);
            if (known?.LastAddedAt + PayoutContract.Wait > state.Time) continue;

            line.EarnedBefore = known?.Earned ?? 0m;
            var inContract = await _blockchain.GetEarnedAsync(line.PayeeWallet, state.Block);
            if (inContract != line.EarnedBefore)
            {
                _logger.LogError(
                    "Nothing is added for {Payee}: they earned {InLedger} USDC according to our books, {InContract} according to the contract",
                    line.PayeeWallet, line.EarnedBefore, inContract);
                continue;
            }
            ready.Add(line);
        }
        return ready;
    }

    /// <summary>
    /// The company wallet can call off all earnings that are still waiting (the
    /// contract's emergencyStop). Ours among them are owed again and are added anew.
    /// </summary>
    private async Task CallOffStoppedAsync(PayoutContractState state)
    {
        foreach (var round in (await _ledger.GetSettlementsBeforeRoundAsync(Contract, state.Round)).GroupBy(s => s.Round))
        {
            var stoppedAt = await _blockchain.GetEmergencyStopTimeAsync(round.Key, state.Block);
            // Earnings whose wait was over by then are the payee's for good.
            foreach (var settlement in round.Where(s => stoppedAt < s.AddedAt + PayoutContract.Wait))
            {
                await _ledger.CallOffAsync(settlement);
                _logger.LogWarning(
                    "The emergency stop of {StoppedAt:u} called off settlement {TxHash}; its {Amount} USDC are owed again",
                    stoppedAt, settlement.TxHash, settlement.Lines.Where(l => l.Accepted).Sum(l => l.Amount));
            }
        }
    }

    private async Task<bool> WaitUntilMinedAsync(OnChainSettlement settlement, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + MiningTimeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(MiningPollInterval, ct);

            var receipt = await _blockchain.GetSettlementReceiptAsync(settlement.TxHash);
            if (receipt == null) continue;

            await ApplyReceiptAsync(settlement, receipt);
            return true;
        }
        return false;
    }

    /// <summary>
    /// Bring a stored settlement up to date with the chain. False when it is
    /// not in a block and could still get into one.
    /// </summary>
    private async Task<bool> AdvanceAsync(OnChainSettlement settlement)
    {
        // Asked before the receipt: if the nonce is used up and there is still
        // no receipt, it was another transaction that used it.
        var nonceUsedUp = await _blockchain.IsNonceUsedUpAsync(settlement.Nonce);
        var receipt = await _blockchain.GetSettlementReceiptAsync(settlement.TxHash);

        if (receipt != null)
        {
            await ApplyReceiptAsync(settlement, receipt);
            return true;
        }

        if (settlement.Status == OnChainSettlementStatus.Mined)
        {
            _logger.LogWarning("Settlement {TxHash} is no longer in a block; its charges are not settled any more", settlement.TxHash);
            await RecordOutcomeAsync(settlement, OnChainSettlementStatus.Sent, blockHash: null, added: []);
        }

        if (nonceUsedUp)
        {
            _logger.LogWarning("Settlement {TxHash} can never be mined; its charges are owed again", settlement.TxHash);
            await _ledger.ReleaseUnpaidAsync(settlement.TxHash);
            await _ledger.SetStatusAsync(settlement.TxHash, OnChainSettlementStatus.Dropped);
            return true;
        }

        await _blockchain.BroadcastAsync(settlement.RawTransaction);
        return false;
    }

    /// <summary>Record what the transaction added and, once it is final, release what it did not.</summary>
    private async Task ApplyReceiptAsync(OnChainSettlement settlement, SettlementReceipt receipt)
    {
        if (settlement.BlockHash != receipt.BlockHash)
        {
            await RecordOutcomeAsync(settlement, OnChainSettlementStatus.Mined, receipt.BlockHash, receipt.Added);

            var accepted = settlement.Lines.Where(l => l.Accepted).ToList();
            _logger.LogInformation("Settlement {TxHash}: {Added} of {Lines} lines added, {Amount} USDC{Reverted}",
                settlement.TxHash, accepted.Count, settlement.Lines.Count, accepted.Sum(l => l.Amount),
                receipt.Succeeded ? "" : " (the contract rejected the transaction)");
        }

        if (receipt.Confirmations < _config.RequiredConfirmations) return;

        var released = await _ledger.ReleaseUnpaidAsync(settlement.TxHash);
        if (released > 0)
            _logger.LogWarning("Settlement {TxHash} did not settle {Count} charges; they are owed again", settlement.TxHash, released);

        await _ledger.SetStatusAsync(settlement.TxHash,
            receipt.Succeeded ? OnChainSettlementStatus.Confirmed : OnChainSettlementStatus.Reverted,
            receipt.BlockHash);
    }

    private Task RecordOutcomeAsync(
        OnChainSettlement settlement, OnChainSettlementStatus status, string? blockHash, List<AddedEarnings> added)
    {
        settlement.Status = status;
        settlement.BlockHash = blockHash;
        settlement.AddedAt = added.FirstOrDefault()?.AddedAt;
        settlement.Round = added.FirstOrDefault()?.Round ?? 0;
        foreach (var line in settlement.Lines)
            line.Accepted = added.Any(a =>
                a.Amount == line.Amount && string.Equals(a.PayeeWallet, line.PayeeWallet, StringComparison.OrdinalIgnoreCase));
        return _ledger.ApplyOutcomeAsync(settlement);
    }
}
