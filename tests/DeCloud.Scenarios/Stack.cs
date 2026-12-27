using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Numerics;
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
    /// <summary>The payout contract: what payees earned, and where they withdraw it.</summary>
    public string PayoutsAddress { get; private set; } = "";
    public string EscrowAddress { get; private set; } = "";
    /// <summary>Where customers send USDC to buy credits; payees are paid from it when they withdraw.</summary>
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
        PayoutsAddress = data.GetProperty("payoutContractAddress").GetString()!;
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

    /// <summary>
    /// Opens the VMs' web addresses (https://name.vms.localhost). Every name leads to the stack's
    /// Caddy on this machine, which signs its certificates itself.
    /// </summary>
    public HttpClient NewBrowser() => new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, 8443, ct);
            return new NetworkStream(socket, ownsSocket: true);
        },
        SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true }
    }) { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>What a payee has earned in the payout contract, in USDC, straight from the chain.</summary>
    public async Task<Earnings> GetEarningsAsync(string wallet)
    {
        const string abi = """[{"type":"function","name":"earningsOf","stateMutability":"view","inputs":[{"name":"payee","type":"address"}],"outputs":[{"name":"earned","type":"uint256"},{"name":"withdrawn","type":"uint256"},{"name":"available","type":"uint256"},{"name":"waiting","type":"uint256"},{"name":"freeAt","type":"uint256"}]}]""";
        var raw = await new Web3(RpcUrl).Eth.GetContract(abi, PayoutsAddress).GetFunction("earningsOf")
            .CallDeserializingToObjectAsync<EarningsOutput>(wallet);
        static decimal Usdc(BigInteger units) => Web3.Convert.FromWei(units, 6);
        return new Earnings(Usdc(raw.Earned), Usdc(raw.Withdrawn), Usdc(raw.Available), Usdc(raw.Waiting));
    }

    public sealed record Earnings(decimal Earned, decimal Withdrawn, decimal Available, decimal Waiting);

    /// <summary>USDC in a wallet.</summary>
    public async Task<decimal> GetUsdcAsync(string wallet) => Web3.Convert.FromWei(
        await new Web3(RpcUrl).Eth.ERC20.GetContractService(UsdcAddress).BalanceOfQueryAsync(wallet), 6);

    /// <summary>Everything ever added to the payout contract, from its own receipts (events).</summary>
    public async Task<List<Addition>> GetAdditionsAsync()
    {
        var added = new Web3(RpcUrl).Eth.GetEvent<EarningsAddedEvent>(PayoutsAddress);
        var events = await added.GetAllChangesAsync(added.CreateFilterInput(
            BlockParameter.CreateEarliest(), BlockParameter.CreateLatest()));
        return events.Select(e => new Addition(
            e.Log.TransactionHash, e.Event.Payee, Web3.Convert.FromWei(e.Event.Amount, 6),
            e.Event.Parts.Select(p => Web3.Convert.FromWei(p, 6)).ToList())).ToList();
    }

    /// <summary>One line the contract added. Parts: CPU, memory, disk, bandwidth, GPU, storage copies, template fee, relay, not recorded.</summary>
    public sealed record Addition(string TxHash, string Payee, decimal Amount, List<decimal> Parts);

    [Event("EarningsAdded")]
    private sealed class EarningsAddedEvent : IEventDTO
    {
        [Parameter("address", "payee", 1, true)] public string Payee { get; set; } = "";
        [Parameter("uint64", "round", 2, true)] public BigInteger Round { get; set; }
        [Parameter("uint256", "amount", 3)] public BigInteger Amount { get; set; }
        [Parameter("uint128[9]", "parts", 4)] public List<BigInteger> Parts { get; set; } = [];
        [Parameter("uint256", "freeAt", 5)] public BigInteger FreeAt { get; set; }
    }

    [FunctionOutput]
    private sealed class EarningsOutput : IFunctionOutputDTO
    {
        [Parameter("uint256", "earned", 1)] public BigInteger Earned { get; set; }
        [Parameter("uint256", "withdrawn", 2)] public BigInteger Withdrawn { get; set; }
        [Parameter("uint256", "available", 3)] public BigInteger Available { get; set; }
        [Parameter("uint256", "waiting", 4)] public BigInteger Waiting { get; set; }
    }

    /// <summary>
    /// Move the chain's clock 24 hours ahead: everything added to the payout contract so
    /// far can be withdrawn, and new earnings can be added for every payee.
    /// </summary>
    public async Task NextDayAsync()
    {
        await AnvilAsync("evm_increaseTime", 24 * 60 * 60);
        await AnvilAsync("evm_mine");
    }

    /// <summary>
    /// <see cref="Eventually"/> for charges that must be settled. A payee gets new earnings at
    /// most once per 24 hours, so a day passes on the chain before every look.
    /// </summary>
    public Task EventuallySettled(string what, TimeSpan timeout, Func<Task<bool>> condition) =>
        Eventually(what, timeout, async () =>
        {
            if (await condition()) return true;
            await NextDayAsync();
            // Time for a settlement run (every 5 s) before the next day.
            await Task.Delay(TimeSpan.FromSeconds(5));
            return false;
        });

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
