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
    /// Get pending deposits from blockchain events
    /// Queries Deposited events from recent blocks and filters by confirmations
    /// </summary>
    public async Task<List<PendingDepositInfo>> GetPendingDepositsAsync(
        string walletAddress,
        int lookbackBlocks = 100)
    {
        int requiredConfirmations = _config.RequiredConfirmations;
        try
        {
            var currentBlock = await GetCurrentBlockAsync();
            var fromBlock = Math.Max(0, currentBlock - lookbackBlocks);

            _logger.LogDebug(
                "Querying pending deposits for {Wallet} from block {From} to {To}",
                walletAddress[..10] + "...", fromBlock, currentBlock);

            // Get Deposited events from escrow contract
            var depositEvent = _web3.Eth.GetEvent<DepositedEventDTO>(_config.EscrowContractAddress);
            var filter = depositEvent.CreateFilterInput(
                new BlockParameter((ulong)fromBlock),
                new BlockParameter((ulong)currentBlock));

            var events = await depositEvent.GetAllChangesAsync(filter);

            // Filter for this wallet and unconfirmed deposits
            var pendingDeposits = new List<PendingDepositInfo>();

            foreach (var evt in events)
            {
                // Skip if not for this wallet
                if (!evt.Event.User.Equals(walletAddress, StringComparison.OrdinalIgnoreCase))
                    continue;

                var blockNumber = (long)evt.Log.BlockNumber.Value;
                var confirmations = (int)(currentBlock - blockNumber);

                // Only include if still pending (< required confirmations)
                if (confirmations < requiredConfirmations)
                {
                    var amount = Web3.Convert.FromWei(evt.Event.Amount, 6);

                    pendingDeposits.Add(new PendingDepositInfo
                    {
                        TxHash = evt.Log.TransactionHash,
                        Amount = amount,
                        Confirmations = confirmations,
                        RequiredConfirmations = requiredConfirmations,
                        CreatedAt = DateTime.UtcNow // v3 Deposited event has no timestamp field
                    });

                    _logger.LogDebug(
                        "Pending deposit: {Amount} USDC, {Confirmations}/{Required} confirmations",
                        amount, confirmations, requiredConfirmations);
                }
            }

            _logger.LogInformation(
                "Found {Count} pending deposits for {Wallet}",
                pendingDeposits.Count, walletAddress[..10] + "...");

            return pendingDeposits;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to query pending deposits for {Wallet}", walletAddress);
            // Return empty list rather than throwing - pending deposits are non-critical
            return new List<PendingDepositInfo>();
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
    /// <remarks>
    /// Uses strongly-typed FunctionMessage DTOs to guarantee correct ABI tuple
    /// encoding. Anonymous C# objects are not reliably encoded as ABI tuples by
    /// Nethereum's GetFunction() path.
    /// </remarks>
    public async Task<SignedSettlement> SignSettleCycleAsync(SettleCycleRequest request)
    {
        var account = new Account(_config.OrchestratorPrivateKey, BigInteger.Parse(_config.ChainId));
        var web3 = new Web3(account, _config.RpcUrl);

        var message = new SettleCycleFunctionMessage
        {
            VmData = new CycleVmDataDto
            {
                Users = request.UserWallets,
                ComputeNodes = request.ComputeNodeWallets,
                ComputeAmounts = request.ComputeAmounts.Select(a => Web3.Convert.ToWei(a, 6)).ToList(),
                BlockCounts = request.BlockCounts.Select(b => (BigInteger)b).ToList(),
                BlockSizeKbs = request.BlockSizeKbs.Select(b => (BigInteger)b).ToList(),
                ReplicationFactors = request.ReplicationFactors.Select(r => (BigInteger)r).ToList(),
                VmIds = request.VmIds
            },
            StorageData = new CycleStorageDataDto
            {
                StorageNodes = request.StorageNodeWallets,
                StorageBytes = request.StorageNodeUsedBytes.Select(b => new BigInteger(b)).ToList()
            },
            CycleId = request.CycleId
        };

        var nonce = await web3.Eth.Transactions.GetTransactionCount
            .SendRequestAsync(account.Address, BlockParameter.CreatePending());
        message.Nonce = nonce.Value;

        var handler = web3.Eth.GetContractTransactionHandler<SettleCycleFunctionMessage>();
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
        var finalBlock = await GetCurrentBlockAsync() - _config.RequiredConfirmations;
        if (finalBlock < 0) return false;

        var used = await _web3.Eth.Transactions.GetTransactionCount.SendRequestAsync(
            new Account(_config.OrchestratorPrivateKey).Address, new BlockParameter((ulong)finalBlock));
        return used.Value > nonce;
    }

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

/// <summary>
/// Event DTO for Deposited event from smart contract
/// </summary>
[Event("Deposited")]
public class DepositedEventDTO : IEventDTO
{
    [Parameter("address", "user", 1, true)]
    public string User { get; set; } = string.Empty;

    [Parameter("uint256", "amount", 2, false)]
    public BigInteger Amount { get; set; }

    [Parameter("uint256", "newBalance", 3, false)]
    public BigInteger NewBalance { get; set; }
}