using Nethereum.Web3;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using Orchestrator.Persistence;

namespace Orchestrator.Services.Settlement;

/// <summary>
/// Settles owed charges on-chain every SettlementInterval.
///
/// A charge must be paid exactly once, even if the orchestrator stops halfway or
/// an RPC reply is lost. So for each transaction:
///   1. sign it, without sending
///   2. store it and tie the charges to its hash
///   3. send it
///   4. mark as settled only the lines its receipt says were paid
///   5. once it is RequiredConfirmations deep, release the lines it skipped
/// Every run first finishes what earlier runs left open (steps 3 to 5), with the
/// same stored transaction, and sends nothing new while an old one is not mined.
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
    private readonly DataStore _dataStore;
    private readonly PaymentConfig _config;
    private readonly ILogger<OnChainSettlementService> _logger;

    public OnChainSettlementService(
        ISettlementService settlementService,
        IBlockchainService blockchain,
        UsageLedger ledger,
        DataStore dataStore,
        PaymentConfig config,
        ILogger<OnChainSettlementService> logger)
    {
        _settlementService = settlementService;
        _blockchain = blockchain;
        _ledger = ledger;
        _dataStore = dataStore;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Automated Settlement Service started - interval: {Interval}, min amount per run: {MinAmount} USDC",
            _config.SettlementInterval, _config.MinSettlementAmount);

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

    private async Task RunAsync(CancellationToken ct)
    {
        await _ledger.ReleaseOrphansAsync();

        foreach (var open in await _ledger.GetOpenSettlementsAsync())
        {
            if (!await AdvanceAsync(open))
            {
                _logger.LogWarning(
                    "Settlement {TxHash} from {CreatedAt:u} is still not mined; nothing new is sent until it is",
                    open.TxHash, open.CreatedAt);
                return;
            }
        }

        var batches = await _settlementService.GetPendingSettlementsAsync();
        var total = batches.Sum(b => b.Amount);
        if (batches.Count == 0 || total < _config.MinSettlementAmount)
        {
            _logger.LogDebug("Nothing to settle yet: {Total} USDC (minimum {MinAmount})", total, _config.MinSettlementAmount);
            return;
        }

        _logger.LogInformation("Settling {Total} USDC in {Count} lines", total, batches.Count);

        foreach (var chunk in batches.Chunk(_config.MaxSettlementsPerBatch))
        {
            ct.ThrowIfCancellationRequested();

            SignedSettlement signed;
            try
            {
                signed = await _blockchain.SignSettleCycleAsync(await BuildSettleCycleRequestAsync(chunk));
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
                Status = OnChainSettlementStatus.Sent,
                Batches = chunk.ToList()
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
            _logger.LogWarning("Settlement {TxHash} is no longer in a block; its charges are unpaid again", settlement.TxHash);
            await _ledger.ApplyPaymentsAsync(settlement.TxHash, []);
            await _ledger.SetStatusAsync(settlement.TxHash, OnChainSettlementStatus.Sent);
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

    /// <summary>Record what the transaction paid and, once it is final, release what it did not.</summary>
    private async Task ApplyReceiptAsync(OnChainSettlement settlement, SettlementReceipt receipt)
    {
        if (settlement.BlockHash != receipt.BlockHash)
        {
            var paid = MatchPayments(settlement, receipt);
            await _ledger.ApplyPaymentsAsync(settlement.TxHash, paid);
            await _ledger.SetStatusAsync(settlement.TxHash, OnChainSettlementStatus.Mined, receipt.BlockHash);

            _logger.LogInformation("Settlement {TxHash}: {Paid} of {Lines} lines paid, {Amount} USDC{Reverted}",
                settlement.TxHash, paid.Count, settlement.Batches.Count, paid.Sum(p => p.Batch.Amount),
                receipt.Succeeded ? "" : " (the contract rejected the transaction)");
        }

        if (receipt.Confirmations < _config.RequiredConfirmations) return;

        var released = await _ledger.ReleaseUnpaidAsync(settlement.TxHash);
        if (released > 0)
            _logger.LogWarning("Settlement {TxHash} did not pay {Count} charges; they are owed again", settlement.TxHash, released);

        await _ledger.SetStatusAsync(settlement.TxHash,
            receipt.Succeeded ? OnChainSettlementStatus.Confirmed : OnChainSettlementStatus.Reverted,
            receipt.BlockHash);
    }

    private static List<SettlementPayment> MatchPayments(OnChainSettlement settlement, SettlementReceipt receipt)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        return receipt.Payments
            .Select(e => new SettlementPayment(
                settlement.Batches.Single(b =>
                    b.VmId == e.VmId && Same(b.UserWallet, e.User) && Same(b.PayeeWallet, e.Node)),
                Web3.Convert.FromWei(e.PlatformFee, 6)))
            .ToList();
    }

    private async Task<SettleCycleRequest> BuildSettleCycleRequestAsync(SettlementBatch[] chunk)
    {
        var request = new SettleCycleRequest();

        foreach (var batch in chunk)
        {
            // The contract charges replicated storage along with compute; a
            // template fee on its own carries none.
            var manifest = batch.IncludesCompute ? await _dataStore.GetManifestAsync(batch.VmId) : null;

            request.UserWallets.Add(batch.UserWallet);
            request.ComputeNodeWallets.Add(batch.PayeeWallet);
            request.ComputeAmounts.Add(batch.Amount);
            request.VmIds.Add(batch.VmId);
            request.BlockCounts.Add(manifest?.BlockCount ?? 0);
            request.BlockSizeKbs.Add(manifest?.BlockSizeKb ?? 1024);
            request.ReplicationFactors.Add(manifest?.ReplicationFactor ?? 0);
        }

        // Active block store nodes share the storage pool by the bytes they hold.
        foreach (var node in (await _dataStore.GetAllNodesAsync()).Where(n =>
            n.BlockStoreInfo?.Status == BlockStoreStatus.Active &&
            n.BlockStoreInfo.UsedBytes > 0 &&
            !string.IsNullOrEmpty(n.WalletAddress)))
        {
            request.StorageNodeWallets.Add(node.WalletAddress!);
            request.StorageNodeUsedBytes.Add(node.BlockStoreInfo!.UsedBytes);
        }

        return request;
    }
}
