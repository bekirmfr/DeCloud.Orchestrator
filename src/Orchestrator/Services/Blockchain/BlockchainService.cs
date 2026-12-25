using Microsoft.Extensions.Options;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Contracts;
using Nethereum.Hex.HexConvertors.Extensions;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using Nethereum.Web3.Accounts;
using Orchestrator.Interfaces.Blockchain;
using Orchestrator.Models;
using Orchestrator.Models.Payment;
using System.Numerics;

/// <summary>
/// Service for blockchain interactions
/// Encapsulates all Web3/Nethereum dependencies
/// </summary>
public class BlockchainService : IBlockchainService
{
    private readonly ILogger<BlockchainService> _logger;
    private readonly PaymentConfig _config;
    private readonly Web3 _web3;

    public BlockchainService(
        ILogger<BlockchainService> logger,
        IOptions<PaymentConfig> config)
    {
        _logger = logger;
        _config = config.Value;
        _web3 = new Web3(_config.RpcUrl);
    }

    /// <summary>
    /// Get confirmed balance from escrow contract
    /// </summary>
    public async Task<decimal> GetEscrowBalanceAsync(string walletAddress)
    {
        try
        {
            var contract = _web3.Eth.GetContract(ESCROW_ABI, _config.EscrowContractAddress);
            var userBalancesFunction = contract.GetFunction("userBalances");

            var balance = await userBalancesFunction.CallAsync<BigInteger>(walletAddress);

            // Convert from wei (6 decimals for USDC)
            var balanceDecimal = Web3.Convert.FromWei(balance, 6);

            _logger.LogDebug(
                "Escrow balance for {Wallet}: {Balance} USDC",
                walletAddress[..10] + "...", balanceDecimal);

            return balanceDecimal;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch escrow balance for {Wallet}", walletAddress);
            throw new Exception($"Failed to fetch on-chain balance: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Get current block number
    /// </summary>
    public async Task<long> GetCurrentBlockAsync()
    {
        try
        {
            var blockNumber = await _web3.Eth.Blocks.GetBlockNumber.SendRequestAsync();
            return (long)blockNumber.Value;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get current block number");
            throw new Exception($"Failed to get current block: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public async Task<List<UsdcTransfer>> GetCreditPurchasesAsync(long fromBlock, long toBlock)
    {
        var transfers = _web3.Eth.GetEvent<UsdcTransferEventDTO>(_config.UsdcTokenAddress);
        var filter = transfers.CreateFilterInput<string?, string>(
            null, _config.CompanyWalletAddress,
            new BlockParameter((ulong)fromBlock), new BlockParameter((ulong)toBlock));

        return (await transfers.GetAllChangesAsync(filter))
            .Where(t => !t.Log.Removed)
            .OrderBy(t => (long)t.Log.BlockNumber.Value).ThenBy(t => (long)t.Log.LogIndex.Value)
            .Select(t => new UsdcTransfer(
                t.Log.TransactionHash, (long)t.Log.LogIndex.Value, (long)t.Log.BlockNumber.Value,
                t.Event.From, Web3.Convert.FromWei(t.Event.Value, 6)))
            .ToList();
    }

    // Last fee read from the contract. It changes only when the owner changes it,
    // and charges carry the fee really taken once they are settled.
    private static readonly TimeSpan FeeMaxAge = TimeSpan.FromMinutes(10);
    private sealed record FeeReading(decimal Ratio, DateTime ReadAt);
    private volatile FeeReading? _fee;

    /// <inheritdoc />
    public async Task<decimal> GetPlatformFeeRatioAsync()
    {
        var known = _fee;
        if (known != null && DateTime.UtcNow - known.ReadAt < FeeMaxAge) return known.Ratio;

        try
        {
            var bps = await Escrow(_web3).GetFunction("platformFeeBps").CallAsync<BigInteger>();
            _fee = new FeeReading((decimal)bps / 10_000m, DateTime.UtcNow);
            return _fee.Ratio;
        }
        catch (Exception ex) when (known != null)
        {
            _logger.LogWarning(ex, "Could not refresh the platform fee; using {Fee:P2} read at {ReadAt:u}",
                known.Ratio, known.ReadAt);
            return known.Ratio;
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT TRANSACTIONS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public async Task<SignedSettlement> SignSettlementAsync(IReadOnlyCollection<SettlementBatch> lines)
    {
        var account = new Account(_config.OrchestratorPrivateKey, BigInteger.Parse(_config.ChainId));
        var web3 = new Web3(account, _config.RpcUrl);

        var message = new BatchReportUsageMessage
        {
            Users = lines.Select(l => l.UserWallet).ToList(),
            Nodes = lines.Select(l => l.PayeeWallet).ToList(),
            Amounts = lines.Select(l => Web3.Convert.ToWei(l.Amount, 6)).ToList(),
            VmIds = lines.Select(l => l.VmId).ToList()
        };

        var nonce = await web3.Eth.Transactions.GetTransactionCount
            .SendRequestAsync(account.Address, BlockParameter.CreatePending());
        message.Nonce = nonce.Value;

        var handler = web3.Eth.GetContractTransactionHandler<BatchReportUsageMessage>();
        var gas = await handler.EstimateGasAsync(_config.EscrowContractAddress, message);
        // Room for a line that is skipped now but payable (more work) by the time it is mined.
        message.Gas = gas.Value * 12 / 10;

        var raw = await handler.SignTransactionAsync(_config.EscrowContractAddress, message);
        if (!raw.StartsWith("0x")) raw = "0x" + raw;

        return new SignedSettlement(
            Nethereum.Util.TransactionUtils.CalculateTransactionHash(raw).EnsureHexPrefix(),
            raw,
            (long)nonce.Value);
    }

    /// <inheritdoc />
    public async Task BroadcastAsync(string rawTransaction)
    {
        try
        {
            await _web3.Eth.Transactions.SendRawTransaction.SendRequestAsync(rawTransaction);
        }
        catch (Exception ex)
        {
            // "already known" when repeated, or the reply got lost. Either way
            // the transaction may be out there: the caller checks the chain.
            _logger.LogWarning("Sending settlement transaction: {Reason}", ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<SettlementReceipt?> GetSettlementReceiptAsync(string txHash)
    {
        var receipt = await _web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(txHash);
        if (receipt?.BlockNumber == null) return null;

        var currentBlock = await GetCurrentBlockAsync();
        var payments = receipt.DecodeAllEvents<UsageReportedEventDTO>()
            .Where(e => string.Equals(e.Log.Address, _config.EscrowContractAddress, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Event)
            .ToList();

        return new SettlementReceipt(
            receipt.Status?.Value == 1,
            receipt.BlockHash,
            currentBlock - (long)receipt.BlockNumber.Value,
            payments);
    }

    /// <inheritdoc />
    public async Task<bool> IsNonceUsedUpAsync(long nonce)
    {
        // Asked of a block that is already final, so neither a re-ordering of the
        // last blocks nor an RPC server that lags behind can give a false yes.
        var used = await _web3.Eth.Transactions.GetTransactionCount.SendRequestAsync(
            new Account(_config.OrchestratorPrivateKey).Address, await FinalBlockAsync());
        return used.Value > nonce;
    }

    /// <inheritdoc />
    public async Task<decimal> GetTotalSettledAsync()
    {
        var total = await Escrow(_web3).GetFunction("totalComputeSettled")
            .CallAsync<BigInteger>(await FinalBlockAsync());
        return Web3.Convert.FromWei(total, 6);
    }

    /// <summary>The newest block that is RequiredConfirmations deep.</summary>
    private async Task<BlockParameter> FinalBlockAsync() =>
        new((ulong)Math.Max(0, await GetCurrentBlockAsync() - _config.RequiredConfirmations));

    private Contract Escrow(Web3 web3) => web3.Eth.GetContract(ESCROW_ABI, _config.EscrowContractAddress);

    // ═══════════════════════════════════════════════════════════════════════════
    // ESCROW CONTRACT ABI (with settlement methods)
    // ═══════════════════════════════════════════════════════════════════════════

    private static readonly string ESCROW_ABI = LoadAbi();

    private static string LoadAbi()
    {
        // Read ABI from embedded resource — works in all build/publish/run modes.
        // LogicalName set in .csproj: <LogicalName>DeCloudEscrow.abi.json</LogicalName>
        var assembly = System.Reflection.Assembly.GetExecutingAssembly();
        using var stream = assembly.GetManifestResourceStream("DeCloudEscrow.abi.json")
            ?? throw new InvalidOperationException(
                "Embedded resource 'DeCloudEscrow.abi.json' not found. " +
                "Ensure contracts/DeCloudEscrow.abi.json is included as EmbeddedResource in the .csproj.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

/// <summary>The token's own record of a transfer.</summary>
[Event("Transfer")]
public class UsdcTransferEventDTO : IEventDTO
{
    [Parameter("address", "from", 1, true)]
    public string From { get; set; } = string.Empty;

    [Parameter("address", "to", 2, true)]
    public string To { get; set; } = string.Empty;

    [Parameter("uint256", "value", 3, false)]
    public BigInteger Value { get; set; }
}
