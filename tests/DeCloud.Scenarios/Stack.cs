using System.Net.Http.Json;
using System.Text.Json;
using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.RPC.Eth.DTOs;
using Nethereum.Web3;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The running local stack: orchestrator URL and local chain. Shared by every test
/// in the collection. Refuses to run against anything that is not the local stack.
/// </summary>
public sealed class Stack : IAsyncLifetime
{
    public Uri OrchestratorUrl { get; } =
        new(Environment.GetEnvironmentVariable("DECLOUD_URL") ?? "http://127.0.0.1:5050");

    public string RpcUrl { get; } =
        Environment.GetEnvironmentVariable("DECLOUD_RPC") ?? "http://127.0.0.1:8545";

    public long ChainId { get; private set; }
    public string UsdcAddress { get; private set; } = "";
    public string EscrowAddress { get; private set; } = "";
    /// <summary>Where customers send USDC to buy credits; it also pays every settlement out of its escrow balance.</summary>
    public string CompanyWallet { get; private set; } = "";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync()
    {
        // Fail closed: these tests create wallets, move test funds and create VMs.
        // They must only ever see the throwaway local stack.
        if (!OrchestratorUrl.IsLoopback)
            throw new InvalidOperationException(
                $"DECLOUD_URL {OrchestratorUrl} is not on this machine. Scenario tests only run against the local stack.");

        var web3 = new Web3(RpcUrl);
        try
        {
            await web3.Client.SendRequestAsync<JsonElement>("anvil_nodeInfo");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"{RpcUrl} is not an Anvil dev chain. Start the stack with dev/decloud-dev up.", ex);
        }

        using var http = NewClient();
        var health = await http.GetAsync("/health");
        if (!health.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Orchestrator at {OrchestratorUrl} is not healthy ({(int)health.StatusCode}). Start the stack with dev/decloud-dev up.");

        var info = await http.GetFromJsonAsync<JsonElement>("/api/payment/deposit-info", Json);
        var data = info.GetProperty("data");
        ChainId = long.Parse(data.GetProperty("chainId").ToString()); // served as a string
        UsdcAddress = data.GetProperty("usdcTokenAddress").GetString()!;
        EscrowAddress = data.GetProperty("escrowContractAddress").GetString()!;
        CompanyWallet = data.GetProperty("companyWalletAddress").GetString()!;
        if (CompanyWallet.Length == 0)
            throw new InvalidOperationException("The orchestrator has no company wallet (Payment__CompanyWalletAddress).");

        var chainId = (long)(await web3.Eth.ChainId.SendRequestAsync()).Value;
        if (chainId != ChainId)
            throw new InvalidOperationException(
                $"Orchestrator expects chain {ChainId} but {RpcUrl} is chain {chainId}.");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public HttpClient NewClient(string? bearer = null)
    {
        var http = new HttpClient { BaseAddress = OrchestratorUrl, Timeout = TimeSpan.FromSeconds(30) };
        if (bearer is not null)
            http.DefaultRequestHeaders.Authorization = new("Bearer", bearer);
        return http;
    }

    /// <summary>USDC a wallet has in the escrow, or (as a payee) has earned there, straight from the chain.</summary>
    public Task<decimal> GetEscrowBalanceAsync(string wallet) => ReadEscrowAsync("userBalances", wallet);
    public Task<decimal> GetEarnedAsync(string wallet) => ReadEscrowAsync("nodePendingPayouts", wallet);

    private async Task<decimal> ReadEscrowAsync(string mapping, string wallet)
    {
        var abi = $$"""[{"type":"function","name":"{{mapping}}","stateMutability":"view","inputs":[{"name":"","type":"address"}],"outputs":[{"type":"uint256"}]}]""";
        var raw = await new Web3(RpcUrl).Eth.GetContract(abi, EscrowAddress).GetFunction(mapping)
            .CallAsync<System.Numerics.BigInteger>(wallet);
        return Web3.Convert.FromWei(raw, 6);
    }

    /// <summary>
    /// What the escrow took from the company wallet for a VM, per payee, fee included,
    /// from the contract's own events.
    /// </summary>
    public async Task<Dictionary<string, decimal>> GetPaymentsAsync(string vmId)
    {
        var usage = new Web3(RpcUrl).Eth.GetEvent<UsageReportedEvent>(EscrowAddress);
        var events = await usage.GetAllChangesAsync(usage.CreateFilterInput<string>(
            CompanyWallet, BlockParameter.CreateEarliest(), BlockParameter.CreateLatest()));
        return events.Where(e => e.Event.VmId == vmId).GroupBy(e => e.Event.Node)
            .ToDictionary(g => g.Key, g => g.Sum(e => Web3.Convert.FromWei(e.Event.Amount, 6)));
    }

    [Event("UsageReported")]
    private sealed class UsageReportedEvent : IEventDTO
    {
        [Parameter("address", "user", 1, true)] public string User { get; set; } = "";
        [Parameter("address", "node", 2, true)] public string Node { get; set; } = "";
        [Parameter("uint256", "amount", 3)] public System.Numerics.BigInteger Amount { get; set; }
        [Parameter("uint256", "nodeShare", 4)] public System.Numerics.BigInteger NodeShare { get; set; }
        [Parameter("uint256", "platformFee", 5)] public System.Numerics.BigInteger PlatformFee { get; set; }
        [Parameter("string", "vmId", 6)] public string VmId { get; set; } = "";
    }

    /// <summary>Send an Anvil-only request, such as pausing block production; returns the result as JSON text.</summary>
    public async Task<string> AnvilAsync(string method, params object[] args) =>
        (await new Web3(RpcUrl).Client.SendRequestAsync<object?>(method, null, args))?.ToString() ?? "";

    /// <summary>
    /// Re-check a condition until it holds or the time runs out. For state that the
    /// system reaches on its own schedule (a VM booting, a heartbeat arriving).
    /// </summary>
    public static async Task Eventually(string what, TimeSpan timeout, Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Timed out after {timeout.TotalSeconds:0}s waiting for {what}.");
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
    }
}

[CollectionDefinition(Name)]
public sealed class StackCollection : ICollectionFixture<Stack>
{
    public const string Name = "local stack";
}
