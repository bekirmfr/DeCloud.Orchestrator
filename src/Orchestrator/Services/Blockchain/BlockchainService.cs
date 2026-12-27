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
using Orchestrator.Services.Blockchain;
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
            .Where(t => !IsSame(t.Event.From, _config.EscrowContractAddress) && !IsSame(t.Event.From, _config.CompanyWalletAddress))
            .OrderBy(t => (long)t.Log.BlockNumber.Value).ThenBy(t => (long)t.Log.LogIndex.Value)
            .Select(t => new UsdcTransfer(
                t.Log.TransactionHash, (long)t.Log.LogIndex.Value, (long)t.Log.BlockNumber.Value,
                t.Event.From, Web3.Convert.FromWei(t.Event.Value, 6)))
            .ToList();
    }

    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    // ═══════════════════════════════════════════════════════════════════════════
    // SETTLEMENT TRANSACTIONS
    // ═══════════════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public async Task<SignedSettlement> SignSettlementAsync(IReadOnlyCollection<SettlementLine> lines)
    {
        var account = new Account(_config.OrchestratorPrivateKey, BigInteger.Parse(_config.ChainId));
        var web3 = new Web3(account, _config.RpcUrl);

        var message = new PayoutContract.AddEarnings
        {
            Lines = lines.Select(l => new PayoutContract.Line
            {
                Payee = l.PayeeWallet,
                EarnedBefore = Web3.Convert.ToWei(l.EarnedBefore, 6),
                Amount = Web3.Convert.ToWei(l.Amount, 6),
                Parts = l.Parts.ToArray().Select(p => Web3.Convert.ToWei(p, 6)).ToList()
            }).ToList()
        };

        var nonce = await web3.Eth.Transactions.GetTransactionCount
            .SendRequestAsync(account.Address, BlockParameter.CreatePending());
        message.Nonce = nonce.Value;

        var handler = web3.Eth.GetContractTransactionHandler<PayoutContract.AddEarnings>();
        var gas = await handler.EstimateGasAsync(_config.PayoutContractAddress, message);
        // Room for a line that is skipped now but accepted (more work) by the time it is mined.
        message.Gas = gas.Value * 12 / 10;

        var raw = await handler.SignTransactionAsync(_config.PayoutContractAddress, message);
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
        var added = receipt.DecodeAllEvents<PayoutContract.EarningsAdded>()
            .Where(e => string.Equals(e.Log.Address, _config.PayoutContractAddress, StringComparison.OrdinalIgnoreCase))
            .Select(e => new AddedEarnings(
                e.Event.Payee,
                Web3.Convert.FromWei(e.Event.Amount, 6),
                (long)e.Event.Round,
                ToTime(e.Event.FreeAt) - PayoutContract.Wait))
            .ToList();

        return new SettlementReceipt(
            receipt.Status?.Value == 1,
            receipt.BlockHash,
            currentBlock - (long)receipt.BlockNumber.Value,
            added);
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
    public async Task<PayoutContractState> GetPayoutContractStateAsync()
    {
        var number = await FinalBlockAsync();
        var block = await _web3.Eth.Blocks.GetBlockWithTransactionsHashesByNumber.SendRequestAsync(number)
            ?? throw new InvalidOperationException($"The RPC server does not have block {number.BlockNumber.Value}.");

        var contract = _web3.Eth.GetContractHandler(_config.PayoutContractAddress);
        Task<T> Read<TFunction, T>() where TFunction : Nethereum.Contracts.FunctionMessage, new() =>
            contract.QueryAsync<TFunction, T>(new TFunction(), number);

        var company = await Read<PayoutContract.Owner, string>();
        var usdc = _web3.Eth.ERC20.GetContractService(_config.UsdcTokenAddress);

        return new PayoutContractState(
            Block: (ulong)number.BlockNumber.Value,
            Time: ToTime(block.Timestamp.Value),
            ServerKey: await Read<PayoutContract.ServerKey, string>(),
            Round: (long)await Read<PayoutContract.Round, BigInteger>(),
            TotalAdded: ToUsdc(await Read<PayoutContract.TotalAdded, BigInteger>()),
            TotalWithdrawn: ToUsdc(await Read<PayoutContract.TotalWithdrawn, BigInteger>()),
            CompanyBalance: ToUsdc(await usdc.BalanceOfQueryAsync(company, number)),
            CompanyApproval: ToUsdc(await usdc.AllowanceQueryAsync(company, _config.PayoutContractAddress, number)));
    }

    /// <inheritdoc />
    public async Task<decimal> GetEarnedAsync(string payeeWallet, ulong block)
    {
        var earnings = await _web3.Eth.GetContractHandler(_config.PayoutContractAddress)
            .QueryDeserializingToObjectAsync<PayoutContract.EarningsOf, PayoutContract.Earnings>(
                new PayoutContract.EarningsOf { Payee = payeeWallet }, new BlockParameter(block));
        return ToUsdc(earnings.Earned);
    }

    /// <inheritdoc />
    public async Task<DateTime> GetEmergencyStopTimeAsync(long round, ulong block) =>
        ToTime(await _web3.Eth.GetContractHandler(_config.PayoutContractAddress)
            .QueryAsync<PayoutContract.StoppedAt, BigInteger>(
                new PayoutContract.StoppedAt { Round = round }, new BlockParameter(block)));

    /// <summary>The newest block that is RequiredConfirmations deep.</summary>
    private async Task<BlockParameter> FinalBlockAsync() =>
        new((ulong)Math.Max(0, await GetCurrentBlockAsync() - _config.RequiredConfirmations));

    /// <summary>
    /// USDC as the contract counts it. A stolen key can add numbers, and a wallet can
    /// approve them, that do not fit a decimal. They become a number that is absurd
    /// but fits, so that the check which must notice them does not fail on them.
    /// </summary>
    private static decimal ToUsdc(BigInteger units) =>
        Web3.Convert.FromWei(BigInteger.Min(units, BigInteger.Pow(10, 24)), 6);

    private static DateTime ToTime(BigInteger unixSeconds) =>
        DateTimeOffset.FromUnixTimeSeconds((long)unixSeconds).UtcDateTime;

    // ═══════════════════════════════════════════════════════════════════════════
    // ESCROW CONTRACT ABI (the old contract: only its balances are still read)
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
