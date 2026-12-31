using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Contracts;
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
    private const string PayoutsAbi = """
        [{"type":"function","name":"withdraw","stateMutability":"nonpayable","inputs":[{"name":"amount","type":"uint256"}],"outputs":[]},
         {"type":"function","name":"emergencyStop","stateMutability":"nonpayable","inputs":[],"outputs":[]},
         {"type":"function","name":"setServerKey","stateMutability":"nonpayable","inputs":[{"name":"serverKey_","type":"address"}],"outputs":[]}]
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
    /// (dev/chain/deploy.sh). Credits are bought from it, payees are paid from it,
    /// and it owns the payout contract.
    /// </summary>
    public static Tenant Company(Stack stack) => new(stack, new EthECKey(
        Environment.GetEnvironmentVariable("DECLOUD_COMPANY_KEY") is { Length: > 0 } key
            ? key
            : throw new InvalidOperationException("DECLOUD_COMPANY_KEY is not set. Run the tests with dev/decloud-dev test.")));

    /// <summary>The owners of the simulated nodes: the throwaway keys that registered them.</summary>
    public static List<Tenant> NodeOwners(Stack stack) =>
        (Environment.GetEnvironmentVariable("DECLOUD_NODE_KEYS") is { Length: > 0 } keys
            ? keys
            : throw new InvalidOperationException("DECLOUD_NODE_KEYS is not set. Run the tests with dev/decloud-dev test."))
        .Split(' ').Select(key => new Tenant(stack, new EthECKey(key))).ToList();

    /// <summary>With a wallet that the test has the key of.</summary>
    public Tenant(Stack stack, EthECKey key)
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

    /// <summary>
    /// USDC comes out of the contract used before credits (Payment:EscrowContractAddress in
    /// appsettings.json) into the company wallet. Anvil sends it as that address, without a key.
    /// </summary>
    public async Task TakeBackFromOldContractAsync(decimal usdc)
    {
        const string oldContract = "0x628F413e7dD058d337D93B4444332dADC9E3F94f";
        var amount = Web3.Convert.ToWei(usdc, 6);
        var token = _web3.Eth.GetContract(UsdcAbi, _stack.UsdcAddress);
        await SendAsync(token.GetFunction("faucet"), "faucet", oldContract, amount);

        await FundGasAsync(oldContract);
        await _web3.Client.SendRequestAsync<object>("anvil_impersonateAccount", null, oldContract);
        var receipt = await new Web3(_stack.RpcUrl).Eth.GetContract(UsdcAbi, _stack.UsdcAddress).GetFunction("transfer")
            .SendTransactionAndWaitForReceiptAsync(oldContract, new HexBigInteger(100_000), null, null, _stack.CompanyWallet, amount);
        Assert.Equal(1, (int)receipt.Status.Value);
    }

    /// <summary>As a payee: withdraw earnings from the payout contract to this wallet.</summary>
    public async Task WithdrawEarningsAsync(decimal usdc)
    {
        await FundGasAsync();
        await SendAsync(Payouts.GetFunction("withdraw"), "withdraw", Web3.Convert.ToWei(usdc, 6));
    }

    /// <summary>As a payee: would the contract let this wallet withdraw that much now?</summary>
    public async Task<bool> CanWithdrawAsync(decimal usdc)
    {
        try
        {
            await _web3.Eth.Transactions.Call.SendRequestAsync(Payouts.GetFunction("withdraw")
                .CreateCallInput(Address, null, null, Web3.Convert.ToWei(usdc, 6)));
            return true;
        }
        catch (Nethereum.JsonRpc.Client.RpcResponseException)
        {
            return false;
        }
    }

    private Nethereum.Contracts.Contract Payouts => _web3.Eth.GetContract(PayoutsAbi, _stack.PayoutsAddress);

    /// <summary>As the company wallet: remove the server key and call off everything that is still waiting.</summary>
    public Task EmergencyStopAsync() => SendAsync(Payouts.GetFunction("emergencyStop"), "emergencyStop");

    /// <summary>
    /// As the company wallet: say which key can add earnings. Give a gas price to outbid
    /// something waiting for the next block; then this returns without waiting to be mined.
    /// Keep the price close: later transactions base their own on the recent ones.
    /// </summary>
    public async Task SetServerKeyAsync(string serverKey, BigInteger? gasPrice = null)
    {
        var set = Payouts.GetFunction("setServerKey");
        if (gasPrice is { } price)
            await set.SendTransactionAsync(Address, Gas, new HexBigInteger(price), null, serverKey);
        else
            await SendAsync(set, "setServerKey", serverKey);
    }

    private async Task<BigInteger> FaucetAsync(decimal usdc)
    {
        var amount = new BigInteger(usdc * 1_000_000m); // USDC has 6 decimals

        await FundGasAsync();
        await SendAsync(_web3.Eth.GetContract(UsdcAbi, _stack.UsdcAddress).GetFunction("faucet"), "faucet", Address, amount);
        return amount;
    }

    /// <summary>Gas money. anvil_setBalance exists only on Anvil (checked by Stack).</summary>
    private Task FundGasAsync(string? address = null) => _web3.Client.SendRequestAsync<object>("anvil_setBalance", null,
        address ?? Address, "0x" + BigInteger.Pow(10, 21).ToString("x"));

    /// <summary>
    /// With the orchestrator's key (<see cref="Admin"/>), as a thief would: add earnings
    /// for a wallet to the payout contract, without the orchestrator knowing.
    /// </summary>
    public async Task AddEarningsDirectlyAsync(string payee, decimal usdc)
    {
        var amount = Web3.Convert.ToWei(usdc, 6);
        var message = new AddEarnings
        {
            Gas = 500_000,
            Lines = [new Line { Payee = payee, Amount = amount, Parts = [amount, 0, 0, 0, 0, 0, 0, 0, 0] }]
        };
        var receipt = await _web3.Eth.GetContractTransactionHandler<AddEarnings>()
            .SendRequestAndWaitForReceiptAsync(_stack.PayoutsAddress, message);
        Assert.True(receipt.Status.Value == 1 && receipt.Logs.Length == 1, "the contract did not add the earnings");
    }

    [Function("addEarnings")]
    private sealed class AddEarnings : FunctionMessage
    {
        [Parameter("tuple[]", "lines", 1, "Line")] public List<Line> Lines { get; set; } = [];
    }

    [Struct("Line")]
    private sealed class Line
    {
        [Parameter("address", "payee", 1)] public string Payee { get; set; } = "";
        [Parameter("uint128", "earnedBefore", 2)] public BigInteger EarnedBefore { get; set; }
        [Parameter("uint128", "amount", 3)] public BigInteger Amount { get; set; }
        [Parameter("uint128[9]", "parts", 4)] public List<BigInteger> Parts { get; set; } = [];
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

    /// <summary>As an author: publish a template, approved by the stack's administrator; returns its id.</summary>
    public async Task<string> PublishTemplateAsync(decimal price, int? tcpPort = null, object? acceptedTerms = null, bool approve = true)
    {
        using var api = Api();
        var spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, acceptedTerms };
        var created = await ReadAsync(await api.PostAsJsonAsync("/api/marketplace/templates/create", new
        {
            name = "Scenario template",
            slug = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            description = "Test template",
            category = "dev-tools",
            minimumSpec = spec,
            recommendedSpec = spec,
            roleCloudInit = "#cloud-config\nruncmd:\n  - echo hello\n",
            pricingModel = price > 0 ? 1 : 0, // PerDeploy : Free
            templatePrice = price,
            exposedPorts = tcpPort is { } port ? new[] { new { port, protocol = "tcp", description = "Test port" } } : [],
            // The same address without checksum capitals, as people often paste it.
            authorRevenueWallet = Address.ToLowerInvariant(),
        }), "create template");
        var templateId = created.GetProperty("data").GetProperty("template").GetProperty("id").GetString()!;

        await ReadAsync(await api.PatchAsync($"/api/marketplace/templates/{templateId}/publish", null), "submit template");

        if (approve) await ApproveTemplateAsync(_stack, templateId);
        return templateId;
    }

    public static async Task ApproveTemplateAsync(Stack stack, string templateId)
    {
        var admin = Admin(stack);
        await admin.SignInAsync();
        using var api = admin.Api();
        var seen = await ReadAsync(await api.GetAsync($"/api/marketplace/templates/{templateId}"), "read the template");
        await ReadAsync(await ApproveAsync(api, seen), "approve template");
    }

    /// <summary>Approves a template as it was when the admin read it.</summary>
    public static Task<HttpResponseMessage> ApproveAsync(HttpClient admin, JsonElement seen) => admin.PostAsJsonAsync(
        $"/api/marketplace/templates/{seen.GetProperty("data").GetProperty("id")}/approve", new { updatedAt = seen.GetProperty("data").GetProperty("updatedAt") });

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

    /// <summary>What is behind the bell: the notices, newest first, and how many are not read.</summary>
    public async Task<(List<JsonElement> Items, int Unread)> GetNoticesAsync()
    {
        using var api = Api();
        var data = (await ReadAsync(await api.GetAsync("/api/user/me/notices"), "notices")).GetProperty("data");
        return (data.GetProperty("items").EnumerateArray().ToList(), data.GetProperty("unread").GetInt32());
    }

    /// <summary>The notices that contain a text.</summary>
    public async Task<List<string>> NoticesAboutAsync(string text) =>
        (await GetNoticesAsync()).Items.Select(n => n.GetProperty("text").GetString()!)
            .Where(t => t.Contains(text, StringComparison.Ordinal)).ToList();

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

    /// <summary>The other of the two simulated nodes.</summary>
    public async Task<string> GetOtherNodeAsync(string nodeId)
    {
        using var api = Api();
        var nodes = (await ReadAsync(await api.GetAsync("/api/nodes/search"), "search nodes")).GetProperty("data");
        return nodes.EnumerateArray().Select(n => n.GetProperty("nodeId").GetString()!).Single(id => id != nodeId);
    }

    /// <summary>"spending" or "earnings" per month: the period that a test is least likely to straddle.</summary>
    public async Task<List<JsonElement>> GetStatisticsAsync(string what)
    {
        using var api = Api();
        var body = await ReadAsync(
            await api.GetAsync($"/api/payment/{what}?period=Month&timeZone=Europe/Istanbul"), what);
        return body.GetProperty("data").EnumerateArray().ToList();
    }

    /// <summary>The on-chain transactions that added this wallet's earnings, newest first.</summary>
    public Task<List<JsonElement>> GetEarningsTransactionsAsync() => GetPaymentListAsync("earnings/transactions");

    /// <summary>Every time credits were added, newest first.</summary>
    public Task<List<JsonElement>> GetPurchasesAsync() => GetPaymentListAsync("purchases");

    private async Task<List<JsonElement>> GetPaymentListAsync(string what)
    {
        using var api = Api();
        var body = await ReadAsync(await api.GetAsync($"/api/payment/{what}"), what);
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
