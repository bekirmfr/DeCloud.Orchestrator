using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using Nethereum.Hex.HexTypes;
using Nethereum.Signer;
using Nethereum.Web3;
using Nethereum.Web3.Accounts;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A tenant with a brand-new throwaway wallet, doing what the web app and the
/// wallet do: Sign-In With Ethereum, ToS acceptance, buying credits with USDC.
/// </summary>
public sealed class Tenant
{
    // Minimal ABIs: only the calls a tenant's wallet makes.
    private const string UsdcAbi = """
        [{"type":"function","name":"faucet","stateMutability":"nonpayable","inputs":[{"name":"to","type":"address"},{"name":"amount","type":"uint256"}],"outputs":[]},
         {"type":"function","name":"approve","stateMutability":"nonpayable","inputs":[{"name":"spender","type":"address"},{"name":"amount","type":"uint256"}],"outputs":[{"type":"bool"}]},
         {"type":"function","name":"transfer","stateMutability":"nonpayable","inputs":[{"name":"to","type":"address"},{"name":"amount","type":"uint256"}],"outputs":[{"type":"bool"}]}]
        """;
    private const string EscrowAbi = """
        [{"type":"function","name":"deposit","stateMutability":"nonpayable","inputs":[{"name":"amount","type":"uint256"}],"outputs":[]},
         {"type":"function","name":"withdrawBalance","stateMutability":"nonpayable","inputs":[{"name":"amount","type":"uint256"}],"outputs":[]}]
        """;

    private static readonly HexBigInteger Gas = new(500_000);

    private readonly Stack _stack;
    private readonly EthECKey _key;
    private readonly Web3 _web3;

    public string Address { get; }
    public string? AccessToken { get; private set; }

    public Tenant(Stack stack) : this(stack, EthECKey.GenerateKey()) { }

    /// <summary>
    /// The stack's administrator: the throwaway key that dev/decloud-dev generated
    /// for the orchestrator wallet (Admin__WalletAddress in dev/compose.yml).
    /// </summary>
    public static Tenant Admin(Stack stack) => new(stack, new EthECKey(
        Environment.GetEnvironmentVariable("DECLOUD_ADMIN_KEY") is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException("DECLOUD_ADMIN_KEY is not set. Run the tests with dev/decloud-dev test.")));

    /// <summary>
    /// The stack's company wallet: the throwaway key that deployed the contracts
    /// (dev/chain/deploy.sh). Credits are bought from it, and it pays every
    /// settlement out of the float it keeps in the escrow.
    /// </summary>
    public static Tenant Company(Stack stack) => new(stack, new EthECKey(
        Environment.GetEnvironmentVariable("DECLOUD_COMPANY_KEY") is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException("DECLOUD_COMPANY_KEY is not set. Run the tests with dev/decloud-dev test.")));

    private Tenant(Stack stack, EthECKey key)
    {
        _stack = stack;
        _key = key;
        Address = _key.GetPublicAddress(); // EIP-55 checksummed
        _web3 = new Web3(new Account(_key, stack.ChainId), stack.RpcUrl);
    }

    public HttpClient Api() => _stack.NewClient(AccessToken);

    /// <summary>Sign-In With Ethereum (EIP-4361), as the web app's wallet login does.</summary>
    public async Task SignInAsync()
    {
        var response = await TrySignInAsync();
        var body = await ReadAsync(response, "sign-in");
        AccessToken = body.GetProperty("data").GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(AccessToken), "sign-in returned no access token");
    }

    /// <summary>
    /// Send a SIWE sign-in and return the raw response. The defaults are what the
    /// web app sends; tests override one field to check the server refuses it.
    /// </summary>
    public async Task<HttpResponseMessage> TrySignInAsync(
        string? domain = null, string? uri = null, long? chainId = null, DateTime? issuedAt = null)
    {
        using var http = _stack.NewClient();
        var nonceResponse = await http.GetFromJsonAsync<JsonElement>("/api/auth/nonce", Stack.Json);
        var nonce = nonceResponse.GetProperty("data").GetProperty("nonce").GetString()!;

        domain ??= _stack.OrchestratorUrl.Authority;
        uri ??= $"{_stack.OrchestratorUrl.Scheme}://{domain}";
        var message =
            $"{domain} wants you to sign in with your Ethereum account:\n" +
            $"{Address}\n\n" +
            "Sign in to DeCloud (scenario test)\n\n" +
            $"URI: {uri}\n" +
            "Version: 1\n" +
            $"Chain ID: {chainId ?? _stack.ChainId}\n" +
            $"Nonce: {nonce}\n" +
            $"Issued At: {issuedAt ?? DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ}";

        return await http.PostAsJsonAsync("/api/auth/wallet", new
        {
            walletAddress = Address,
            message,
            signature = Sign(message),
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        });
    }

    /// <summary>Accept the current Terms of Service, as tos.js does.</summary>
    public async Task AcceptTosAsync()
    {
        using var http = Api();
        var tos = (await http.GetFromJsonAsync<JsonElement>("/api/tos", Stack.Json)).GetProperty("data");
        var version = tos.GetProperty("version").GetString()!;
        var hash = tos.GetProperty("hash").GetString()!;
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var message =
            "DeCloud Terms of Service Acceptance\n" +
            $"Wallet: {Address}\n" +
            $"Version: {version}\n" +
            $"Hash: {hash}\n" +
            $"Timestamp: {timestamp}";

        var response = await http.PostAsJsonAsync("/api/tos/accept",
            new { version, hash, timestamp, signature = Sign(message) });
        var body = await ReadAsync(response, "ToS acceptance");
        Assert.True(body.GetProperty("data").GetProperty("accepted").GetBoolean());
    }

    /// <summary>
    /// Get test USDC from the MockUSDC faucet and buy credits with it: the same
    /// transaction the web app sends, a plain transfer to the company wallet.
    /// </summary>
    public async Task BuyCreditsAsync(decimal usdc)
    {
        var amount = await FaucetAsync(usdc);
        var usdcContract = _web3.Eth.GetContract(UsdcAbi, _stack.UsdcAddress);
        await SendAsync(usdcContract.GetFunction("transfer"), "transfer", _stack.CompanyWallet, amount);
    }

    /// <summary>As the company wallet: put test USDC into the escrow, where payouts are taken from.</summary>
    public async Task DepositFloatAsync(decimal usdc)
    {
        var amount = await FaucetAsync(usdc);
        var usdcContract = _web3.Eth.GetContract(UsdcAbi, _stack.UsdcAddress);
        var escrow = _web3.Eth.GetContract(EscrowAbi, _stack.EscrowAddress);
        await SendAsync(usdcContract.GetFunction("approve"), "approve", _stack.EscrowAddress, amount);
        await SendAsync(escrow.GetFunction("deposit"), "deposit", amount);
    }

    private async Task<BigInteger> FaucetAsync(decimal usdc)
    {
        var amount = new BigInteger(usdc * 1_000_000m); // USDC has 6 decimals

        // Gas money. anvil_setBalance exists only on Anvil (checked by Stack).
        await _web3.Client.SendRequestAsync<object>("anvil_setBalance", null,
            Address, "0x" + BigInteger.Pow(10, 21).ToString("x"));

        await SendAsync(_web3.Eth.GetContract(UsdcAbi, _stack.UsdcAddress).GetFunction("faucet"), "faucet", Address, amount);
        return amount;
    }

    /// <summary>
    /// As the company wallet: send, without waiting for it to be mined, a transaction
    /// that takes the whole float out of the escrow. Give a gas price to outbid something
    /// waiting for the next block. Keep it close: later transactions base their own price
    /// on the recent ones.
    /// </summary>
    public async Task SendWithdrawFloatAsync(BigInteger gasPrice)
    {
        var withdraw = _web3.Eth.GetContract(EscrowAbi, _stack.EscrowAddress).GetFunction("withdrawBalance");
        await withdraw.SendTransactionAsync(Address, Gas, new HexBigInteger(gasPrice), null, BigInteger.Zero);
    }

    /// <summary>
    /// With the orchestrator's key (<see cref="Admin"/>): have the escrow move money
    /// from a user to this wallet, without the orchestrator knowing.
    /// </summary>
    public async Task SettleDirectlyAsync(string user, decimal usdc)
    {
        const string abi = """[{"type":"function","name":"batchReportUsage","stateMutability":"nonpayable","inputs":[{"name":"users","type":"address[]"},{"name":"nodes","type":"address[]"},{"name":"amounts","type":"uint256[]"},{"name":"vmIds","type":"string[]"}],"outputs":[]}]""";
        var receipt = await _web3.Eth.GetContract(abi, _stack.EscrowAddress).GetFunction("batchReportUsage")
            .SendTransactionAndWaitForReceiptAsync(Address, new HexBigInteger(500_000), null, CancellationToken.None,
                new[] { user }, new[] { Address }, new[] { Web3.Convert.ToWei(usdc, 6) }, new[] { "not-in-the-ledger" });
        if (receipt.Status.Value != 1) throw new InvalidOperationException("direct settlement failed");
    }

    /// <summary>Signed in, ToS accepted, and <paramref name="usdc"/> of credits bought and visible.</summary>
    public static async Task<Tenant> ReadyWithCreditsAsync(Stack stack, decimal usdc)
    {
        var tenant = new Tenant(stack);
        await tenant.SignInAsync();
        await tenant.AcceptTosAsync();
        await tenant.BuyCreditsAsync(usdc);
        await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () =>
            await tenant.GetBalanceAsync() >= usdc);
        return tenant;
    }

    /// <summary>Create the smallest ordinary VM (1 vCPU, 1 GB RAM, 10 GB disk); returns its id.</summary>
    public Task<string> CreateSmallVmAsync() => CreateVmAsync(cpuCores: 1, memoryGb: 1);

    /// <summary>Create a VM with a 10 GB disk; returns its id. A bigger one is worth charging for sooner.</summary>
    public async Task<string> CreateVmAsync(
        int cpuCores, int memoryGb, int replicationFactor = 0, params object[] constraints)
    {
        using var api = Api();
        var created = await ReadAsync(await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            spec = new
            {
                virtualCpuCores = cpuCores,
                memoryBytes = memoryGb * 1024L * 1024 * 1024,
                diskBytes = 10L * 1024 * 1024 * 1024,
                replicationFactor,
                constraints,
            },
        }), "create VM");
        return created.GetProperty("data").GetProperty("vmId").GetString()!;
    }

    public async Task<HttpResponseMessage> TryStartVmAsync(string vmId)
    {
        using var api = Api();
        return await api.PostAsJsonAsync($"/api/vms/{vmId}/action", new { action = 0 }); // VmAction.Start
    }

    public async Task<JsonElement> GetVmAsync(string vmId)
    {
        using var api = Api();
        var body = await ReadAsync(await api.GetAsync($"/api/vms/{vmId}"), "get VM");
        return body.GetProperty("data");
    }

    /// <summary>Wait until the VM reaches <paramref name="status"/>; fails at once if it goes to Error.</summary>
    public async Task<JsonElement> WaitForVmAsync(string vmId, DeCloud.Shared.Enums.VmStatus status, TimeSpan timeout)
    {
        JsonElement vm = default;
        await Stack.Eventually($"VM {vmId} to be {status}", timeout, async () =>
        {
            vm = (await GetVmAsync(vmId)).GetProperty("vm");
            var current = (DeCloud.Shared.Enums.VmStatus)vm.GetProperty("status").GetInt32();
            Assert.NotEqual(DeCloud.Shared.Enums.VmStatus.Error, current);
            return current == status;
        });
        return vm;
    }

    public async Task<decimal> GetBalanceAsync()
    {
        using var http = Api();
        var body = await ReadAsync(await http.GetAsync("/api/payment/balance"), "balance");
        return body.GetProperty("data").GetProperty("balance").GetDecimal();
    }

    public async Task<List<JsonElement>> GetUsageAsync(string vmId)
    {
        using var api = Api();
        var body = await ReadAsync(await api.GetAsync($"/api/payment/usage?vmId={vmId}&pageSize=100"), "usage");
        return body.GetProperty("data").EnumerateArray().ToList();
    }

    public async Task<string> GetNodeWalletAsync(string nodeId)
    {
        using var api = Api();
        var body = await ReadAsync(await api.GetAsync($"/api/nodes/{nodeId}"), "get node");
        return body.GetProperty("data").GetProperty("walletAddress").GetString()!;
    }

    /// <summary>"spending" or "earnings" per month: the period that a test is least likely to straddle.</summary>
    public async Task<List<JsonElement>> GetStatisticsAsync(string what)
    {
        using var api = Api();
        var body = await ReadAsync(
            await api.GetAsync($"/api/payment/{what}?period=Month&timeZone=Europe/Istanbul"), what);
        return body.GetProperty("data").EnumerateArray().ToList();
    }

    /// <summary>The on-chain transactions behind "spending" or "earnings", newest first.</summary>
    public async Task<List<JsonElement>> GetTransactionsAsync(string what)
    {
        using var api = Api();
        var body = await ReadAsync(
            await api.GetAsync($"/api/payment/{what}/transactions"), $"{what} transactions");
        return body.GetProperty("data").EnumerateArray().ToList();
    }

    public async Task DeleteVmAsync(string vmId)
    {
        using var api = Api();
        await ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}"), "delete VM");
        await WaitForVmAsync(vmId, DeCloud.Shared.Enums.VmStatus.Deleted, TimeSpan.FromMinutes(3));
    }

    private async Task SendAsync(Nethereum.Contracts.Function function, string what, params object[] args)
    {
        var receipt = await function.SendTransactionAndWaitForReceiptAsync(
            Address, Gas, null, null, args);
        Assert.True(receipt.Status.Value == 1, $"{what} transaction reverted ({receipt.TransactionHash})");
    }

    private string Sign(string message) =>
        new EthereumMessageSigner().EncodeUTF8AndSign(message, _key);

    /// <summary>Read an ApiResponse and fail the test with the server's own error if it was refused.</summary>
    public static async Task<JsonElement> ReadAsync(HttpResponseMessage response, string what)
    {
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode,
            $"{what} failed: HTTP {(int)response.StatusCode} {text}");
        var body = JsonSerializer.Deserialize<JsonElement>(text, Stack.Json);
        Assert.True(body.GetProperty("success").GetBoolean(), $"{what} failed: {text}");
        return body;
    }
}
