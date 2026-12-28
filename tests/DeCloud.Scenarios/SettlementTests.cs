using System.Net;
using System.Net.Http.Json;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeCloud.Shared.Enums;
using Nethereum.Hex.HexTypes;
using Nethereum.Web3;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Settlement on the local stack, which settles every few seconds however little
/// is owed (Payment__* settings in dev/compose.yml). Customers pay with credits;
/// what payees earned is added to the payout contract, and they withdraw it from
/// the company wallet 24 hours later. The tests move the chain's clock for that.
/// What the orchestrator says is settled is always checked against the contract.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "settlement")]
public sealed class SettlementTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public SettlementTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_running_vm_is_settled_exactly_once()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        // Several settlements, so a charge that is settled twice would show.
        await _stack.EventuallySettled("two settlements", SettleTimeout, async () =>
            SettlementTxs(await tenant.GetUsageAsync(vmId)).Count >= 2);

        await tenant.DeleteVmAsync(vmId);
        var usage = await WaitUntilAllSettledAsync(tenant, vmId);

        await AssertSuccessfulAsync(usage);
        Assert.Equal(usage.Sum(Cost), 25m - await tenant.GetBalanceAsync());
        await AssertContractMatchesBooksAsync();

        // The monthly statistics add up to the same charges, split by resource.
        var month = await tenant.GetStatisticsAsync("spending");
        Assert.All(month, row => Assert.Equal(vmId, row.GetProperty("vmId").GetString()));
        Assert.Equal(usage.Sum(Cost), month.Sum(r => r.GetProperty("total").GetDecimal()));
        Assert.Equal(usage.Sum(u => u.GetProperty("split").GetProperty("cpu").GetDecimal()),
            month.Sum(r => r.GetProperty("resources").GetProperty("cpu").GetDecimal()));

        // The books as a whole: every charge is split fully between payee and platform,
        // and nobody has used more credit than they bought.
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        JsonElement books = default;
        await Stack.Eventually("a books check that has seen these charges", SettleTimeout, async () =>
            (books = await CheckAsync(admin, "books-check")).GetProperty("charged").GetDecimal() >= usage.Sum(Cost));
        Assert.True(books.GetProperty("balanced").GetBoolean(), $"the books do not add up: {books}");
        Assert.Empty(books.GetProperty("overdrawn").EnumerateArray());
        Assert.True(books.GetProperty("creditsAdded").GetDecimal() >= 25m);
    }


    [Fact]
    public async Task A_paid_template_pays_its_author()
    {
        const decimal price = 2m;

        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        var templateId = await PublishTemplateAsync(author, price);

        // The fee alone is not enough: the VM must be able to run too.
        using (var poor = (await Tenant.ReadyWithCreditsAsync(_stack, price)).Api())
        {
            var refused = await poor.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-poor" });
            Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("one-time template fee", await refused.Content.ReadAsStringAsync());
        }

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        var deployed = await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-paid" }),
            "deploy paid template");
        var vmId = deployed.GetProperty("data").GetProperty("vmId").GetString()!;
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        JsonElement fee = default;
        await Stack.Eventually("the template fee to be settled", SettleTimeout, async () =>
        {
            fee = (await tenant.GetUsageAsync(vmId)).SingleOrDefault(u => u.GetProperty("kind").GetString() == "TemplateFee");
            return fee.ValueKind == JsonValueKind.Object && IsSettled(fee);
        });
        Assert.Equal(price, fee.GetProperty("cost").GetDecimal());

        // The author earned the price minus the platform fee, 15% by default, all of it as a
        // template fee. The money waits 24 hours; then the author withdraws it, in parts if
        // they like, and it comes straight from the company wallet.
        const decimal net = price * 0.85m;
        Assert.Equal(new Stack.Earnings(net, 0m, 0m, net), await _stack.GetEarningsAsync(author.Address));
        var added = Assert.Single(await _stack.GetAdditionsAsync(), a => a.Payee == author.Address);
        Assert.Equal(net, added.Parts[6]);
        Assert.False(await author.CanWithdrawAsync(net), "the author could withdraw before the 24 hours were over");

        await _stack.NextDayAsync();
        Assert.False(await author.CanWithdrawAsync(net + 0.000001m), "the author could withdraw more than earned");
        await author.WithdrawEarningsAsync(0.7m);
        await author.WithdrawEarningsAsync(net - 0.7m);
        Assert.Equal(net, await _stack.GetUsdcAsync(author.Address));
        Assert.Equal(new Stack.Earnings(net, net, 0m, 0m), await _stack.GetEarningsAsync(author.Address));
        Assert.Equal(0m, await _stack.GetUsdcAsync(_stack.PayoutsAddress));

        using var authorApi = author.Api();
        var earnings = await Tenant.ReadAsync(
            await authorApi.GetAsync("/api/marketplace/templates/my/earnings"), "template earnings");
        Assert.Equal(price * 0.85m, earnings.GetProperty("data").GetProperty(templateId).GetProperty("net").GetDecimal());

        // Both sides see the fee in their statistics: the author after the platform fee.
        var earned = Assert.Single(await author.GetStatisticsAsync("earnings"));
        Assert.Equal("Template", earned.GetProperty("source").GetString());
        Assert.Equal(templateId, earned.GetProperty("sourceId").GetString());
        Assert.Equal(price * 0.85m, earned.GetProperty("total").GetDecimal());
        Assert.Equal(price * 0.85m, earned.GetProperty("settled").GetDecimal());
        Assert.Equal(price, (await tenant.GetStatisticsAsync("spending")).Sum(r => r.GetProperty("templateFees").GetDecimal()));

        // The platform sees its part of the same fee, and nobody else does.
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        var kept = Assert.Single(await admin.GetStatisticsAsync("platform-earnings"),
            r => r.GetProperty("sourceId").GetString() == templateId);
        Assert.Equal("Template", kept.GetProperty("source").GetString());
        Assert.Equal(price * 0.15m, kept.GetProperty("total").GetDecimal());
        Assert.Equal(HttpStatusCode.Forbidden, (await authorApi.GetAsync("/api/payment/platform-earnings")).StatusCode);

        // The author finds the transaction that added it, after the platform fee.
        var payout = Assert.Single(await author.GetEarningsTransactionsAsync());
        Assert.Equal(fee.GetProperty("settlementTxHash").GetString(), payout.GetProperty("txHash").GetString());
        Assert.Equal(price * 0.85m, payout.GetProperty("total").GetDecimal());
        Assert.Equal(price * 0.85m, payout.GetProperty("templateFees").GetDecimal());
        Assert.Equal(price * 0.15m, payout.GetProperty("platformFee").GetDecimal());
        Assert.Empty(await tenant.GetEarningsTransactionsAsync());

        await tenant.DeleteVmAsync(vmId);
        var usage = await WaitUntilAllSettledAsync(tenant, vmId);
        Assert.Equal(usage.Sum(Cost), 25m - await tenant.GetBalanceAsync());
        await AssertContractMatchesBooksAsync();
    }

    [Fact]
    public async Task Charges_the_contract_refuses_stay_owed_until_it_accepts_them()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Stack.Eventually("a charge", SettleTimeout, async () => (await tenant.GetUsageAsync(vmId)).Count > 0);

        // Take the server key away under a settlement that was already sent: pause the
        // chain, wait for the settlement to be in the queue, and overtake it in the same block.
        var company = Tenant.Company(_stack);
        var serverKey = Tenant.Admin(_stack).Address;
        var refused = "";
        try
        {
            await _stack.NextDayAsync();
            await _stack.AnvilAsync("evm_setIntervalMining", 0);
            try
            {
                await Stack.Eventually("a settlement waiting to be mined", SettleTimeout, async () =>
                {
                    refused = await _stack.AnvilAsync("txpool_content");
                    if (refused.Contains(_stack.PayoutsAddress[2..], StringComparison.OrdinalIgnoreCase)) return true;
                    // Nothing yet: perhaps every payee had just been settled. Another day.
                    await _stack.NextDayAsync();
                    await Task.Delay(TimeSpan.FromSeconds(5));
                    return false;
                });
                await company.SetServerKeyAsync(Nobody, 2 * HighestGasPrice(refused));
                await _stack.AnvilAsync("evm_mine");
            }
            finally
            {
                await _stack.AnvilAsync("evm_setIntervalMining", 1);
            }

            // Give the orchestrator time for a few more runs. Nothing can be settled, and
            // nothing is lost: the charges are owed again.
            var before = SettlementTxs(await tenant.GetUsageAsync(vmId));
            await Task.Delay(TimeSpan.FromSeconds(20));
            await _stack.NextDayAsync();
            await Task.Delay(TimeSpan.FromSeconds(10));
            var usage = await tenant.GetUsageAsync(vmId);
            Assert.Equal(before, SettlementTxs(usage));
            Assert.Contains(usage, u => !IsSettled(u));
        }
        finally
        {
            // The other scenarios need it too.
            await company.SetServerKeyAsync(serverKey);
        }

        await tenant.DeleteVmAsync(vmId);
        var settled = await WaitUntilAllSettledAsync(tenant, vmId);
        await AssertSuccessfulAsync(settled);
        Assert.Equal(settled.Sum(Cost), 25m - await tenant.GetBalanceAsync());
        await AssertContractMatchesBooksAsync();
    }

    [Fact]
    public async Task What_an_emergency_stop_calls_off_is_owed_again_and_settled_once()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await _stack.EventuallySettled("a settlement", SettleTimeout, async () =>
            SettlementTxs(await tenant.GetUsageAsync(vmId)).Count >= 1);
        // Everything settled so far is the payees' for good; what comes now is still waiting.
        await _stack.NextDayAsync();
        var safe = SettlementTxs(await tenant.GetUsageAsync(vmId));
        await Stack.Eventually("a settlement that is still waiting", SettleTimeout, async () =>
            !SettlementTxs(await tenant.GetUsageAsync(vmId)).IsSubsetOf(safe));
        await tenant.DeleteVmAsync(vmId);
        var waiting = SettlementTxs(await tenant.GetUsageAsync(vmId)).Except(safe).ToHashSet();

        var company = Tenant.Company(_stack);
        try
        {
            await company.EmergencyStopAsync();
            await Stack.Eventually("the called off charges to be owed again", SettleTimeout, async () =>
                !SettlementTxs(await tenant.GetUsageAsync(vmId)).Overlaps(waiting));
            var usage = await tenant.GetUsageAsync(vmId);
            Assert.Contains(usage, u => !IsSettled(u));
            Assert.Superset(safe, SettlementTxs(usage));
        }
        finally
        {
            await company.SetServerKeyAsync(Tenant.Admin(_stack).Address);
        }

        var settled = await WaitUntilAllSettledAsync(tenant, vmId);
        Assert.DoesNotContain(SettlementTxs(settled), waiting.Contains);
        Assert.Equal(settled.Sum(Cost), 25m - await tenant.GetBalanceAsync());
        await AssertContractMatchesBooksAsync();
    }

    [Fact]
    public async Task Earnings_the_ledger_does_not_know_are_noticed()
    {
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        var before = (await CheckAsync(admin, "ledger-check")).GetProperty("difference").GetDecimal();

        // Add 1 USDC of earnings behind the orchestrator's back, with its own key.
        await admin.AddEarningsDirectlyAsync(new Tenant(_stack).Address, 1m);

        JsonElement check = default;
        await Stack.Eventually("the check to notice them", SettleTimeout, async () =>
            (check = await CheckAsync(admin, "ledger-check")).GetProperty("difference").GetDecimal() == before - 1m);

        // The same check says whether the company wallet can pay everybody.
        Assert.Equal(0m, check.GetProperty("shortfall").GetDecimal());
        Assert.True(check.GetProperty("companyBalance").GetDecimal() > 0m);
    }

    [Fact]
    public async Task The_companys_own_money_does_not_become_credits()
    {
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        // Everything added so far, by a check made after this moment.
        async Task<decimal> AddedAsync()
        {
            var now = DateTime.UtcNow;
            JsonElement books = default;
            await Stack.Eventually("a new books check", SettleTimeout, async () =>
                (books = await CheckAsync(admin, "books-check")).GetProperty("checkedAt").GetDateTime() > now);
            return books.GetProperty("creditsAdded").GetDecimal();
        }
        var before = await AddedAsync();

        // The purchase comes later on the chain, so once it counts, the other transfer has been read too.
        await Tenant.Company(_stack).TakeBackFromOldEscrowAsync(3m);
        await Tenant.ReadyWithCreditsAsync(_stack, 5m);

        Assert.Equal(before + 5m, await AddedAsync());
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private const string Nobody = "0x0000000000000000000000000000000000000000";

    /// <summary>The last result of one of the administrator's checks; waits for the first one to complete.</summary>
    private static async Task<JsonElement> CheckAsync(Tenant admin, string name)
    {
        using var api = admin.Api();
        JsonElement check = default;
        await Stack.Eventually($"a {name}", SettleTimeout, async () =>
        {
            // No "data" until the first check has completed.
            var body = await Tenant.ReadAsync(await api.GetAsync($"/api/payment/{name}"), name);
            return body.TryGetProperty("data", out check) && check.ValueKind == JsonValueKind.Object;
        });
        return check;
    }

    private static bool IsSettled(JsonElement charge) => charge.GetProperty("settled").GetBoolean();
    private static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

    private static HashSet<string> SettlementTxs(IEnumerable<JsonElement> usage) =>
        usage.Where(IsSettled).Select(u => u.GetProperty("settlementTxHash").GetString()!).ToHashSet();

    private async Task<List<JsonElement>> WaitUntilAllSettledAsync(Tenant tenant, string vmId)
    {
        List<JsonElement> usage = new();
        await _stack.EventuallySettled("every charge to be settled", SettleTimeout, async () =>
        {
            usage = await tenant.GetUsageAsync(vmId);
            return usage.Count > 0 && usage.All(IsSettled);
        });
        return usage;
    }

    private async Task AssertSuccessfulAsync(IEnumerable<JsonElement> usage)
    {
        var web3 = new Web3(_stack.RpcUrl);
        foreach (var tx in SettlementTxs(usage))
        {
            var receipt = await web3.Eth.Transactions.GetTransactionReceipt.SendRequestAsync(tx);
            Assert.True(receipt?.Status.Value == 1, $"settlement {tx} is not a successful transaction");
        }
    }

    /// <summary>
    /// Everything together, so nothing is settled twice or lost: what the payees have
    /// earned in the contract is their share of all settled charges. USDC has 6 decimals,
    /// so each line of a settlement may be up to one millionth lower.
    /// </summary>
    private async Task AssertContractMatchesBooksAsync()
    {
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        decimal inBooks = 0m, inContract = 0m;
        var lines = 0;
        await Stack.Eventually("the contract and the books to agree", TimeSpan.FromMinutes(1), async () =>
        {
            var books = await CheckAsync(admin, "books-check");
            inBooks = books.GetProperty("payeeShare").GetDecimal() - books.GetProperty("owedToPayees").GetDecimal();

            // Without what Earnings_the_ledger_does_not_know_are_noticed added.
            var ours = (await CheckAsync(admin, "ledger-check")).GetProperty("difference").GetDecimal();
            var additions = await _stack.GetAdditionsAsync();
            lines = additions.Count;
            inContract = ours;
            foreach (var payee in additions.Select(a => a.Payee).Distinct())
                inContract += (await _stack.GetEarningsAsync(payee)).Earned;
            return inBooks - inContract is >= 0m && inBooks - inContract <= 0.000001m * lines;
        });
    }

    private static BigInteger HighestGasPrice(string transactions) =>
        Regex.Matches(transactions, "\"(?:gasPrice|maxFeePerGas)\":\\s*\"(0x[0-9a-fA-F]+)\"")
            .Max(m => new HexBigInteger(m.Groups[1].Value).Value);

    private async Task<string> PublishTemplateAsync(Tenant author, decimal price)
    {
        using var api = author.Api();
        var spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30 };
        var created = await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/marketplace/templates/create", new
        {
            name = "Scenario paid template",
            slug = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            description = "Test template with a price",
            category = "dev-tools",
            minimumSpec = spec,
            recommendedSpec = spec,
            roleCloudInit = "#cloud-config\nruncmd:\n  - echo hello\n",
            pricingModel = 1, // PerDeploy
            templatePrice = price,
            // The same address without checksum capitals, as people often paste it.
            authorRevenueWallet = author.Address.ToLowerInvariant(),
        }), "create template");
        var templateId = created.GetProperty("data").GetProperty("template").GetProperty("id").GetString()!;

        await Tenant.ReadAsync(await api.PatchAsync($"/api/marketplace/templates/{templateId}/publish", null), "submit template");

        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        using var adminApi = admin.Api();
        await Tenant.ReadAsync(await adminApi.PostAsync($"/api/marketplace/templates/{templateId}/approve", null), "approve template");
        return templateId;
    }
}
