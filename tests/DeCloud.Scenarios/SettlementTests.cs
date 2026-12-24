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
/// is owed (Payment__* settings in dev/compose.yml). What the orchestrator says is
/// settled is always checked against what the escrow contract holds.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class SettlementTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan SettleTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public SettlementTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_running_vm_is_settled_exactly_once()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        // Several settlements, so a charge that is paid twice would show.
        await Stack.Eventually("two settlements", SettleTimeout, async () =>
            SettlementTxs(await tenant.GetUsageAsync(vmId)).Count >= 2);

        await tenant.DeleteVmAsync(vmId);
        var usage = await WaitUntilAllSettledAsync(tenant, vmId);

        await AssertSuccessfulAsync(usage);
        await AssertEscrowPaidAsync(tenant, 25m, usage);

        // The monthly statistics add up to the same charges, split by resource.
        var month = await tenant.GetStatisticsAsync("spending");
        Assert.All(month, row => Assert.Equal(vmId, row.GetProperty("vmId").GetString()));
        Assert.Equal(usage.Sum(Cost), month.Sum(r => r.GetProperty("total").GetDecimal()));
        Assert.Equal(usage.Sum(u => u.GetProperty("split").GetProperty("cpu").GetDecimal()),
            month.Sum(r => r.GetProperty("resources").GetProperty("cpu").GetDecimal()));

        // The list of transactions holds each settlement once, newest first, with what it paid for.
        var transactions = await tenant.GetTransactionsAsync("spending");
        Assert.Equal(SettlementTxs(usage).Order(), transactions.Select(TxHash).Order());
        Assert.Equal(transactions.OrderByDescending(SentAt).Select(TxHash), transactions.Select(TxHash));
        Assert.All(transactions, t =>
        {
            var charges = usage.Where(u => u.GetProperty("settlementTxHash").GetString() == TxHash(t)).ToList();
            Assert.Equal(charges.Sum(Cost), t.GetProperty("total").GetDecimal());
            Assert.Equal(charges.Sum(u => u.GetProperty("split").GetProperty("cpu").GetDecimal()),
                t.GetProperty("resources").GetProperty("cpu").GetDecimal());
            Assert.Equal(0m, t.GetProperty("unspecified").GetDecimal());
        });
    }

    private static string TxHash(JsonElement transaction) => transaction.GetProperty("txHash").GetString()!;
    private static DateTime SentAt(JsonElement transaction) => transaction.GetProperty("sentAt").GetDateTime();

    [Fact]
    public async Task A_paid_template_pays_its_author()
    {
        const decimal price = 2m;

        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        var templateId = await PublishTemplateAsync(author, price);

        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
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

        // The author can withdraw the price minus the contract's fee, 15% by default.
        Assert.Equal(price * 0.85m, await _stack.GetEarnedAsync(author.Address));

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

        // And both find it in the same transaction: the tenant in full, the author after the platform fee.
        var payout = Assert.Single(await author.GetTransactionsAsync("earnings"));
        Assert.Equal(price * 0.85m, payout.GetProperty("total").GetDecimal());
        Assert.Equal(price * 0.85m, payout.GetProperty("templateFees").GetDecimal());
        Assert.Equal(price * 0.15m, payout.GetProperty("platformFee").GetDecimal());
        var charge = Assert.Single(await tenant.GetTransactionsAsync("spending"), t => TxHash(t) == TxHash(payout));
        Assert.Equal(price, charge.GetProperty("templateFees").GetDecimal());
        Assert.Empty(await author.GetTransactionsAsync("spending"));

        await tenant.DeleteVmAsync(vmId);
        var usage = await WaitUntilAllSettledAsync(tenant, vmId);
        await AssertEscrowPaidAsync(tenant, 25m, usage);
    }

    [Fact]
    public async Task A_charge_the_contract_skips_stays_owed_until_it_is_paid()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        // Let the tenant take the money out from under a settlement that was
        // already sent: pause the chain, wait for the settlement to be in the
        // queue, and have a withdrawal overtake it in the same block.
        await _stack.AnvilAsync("evm_setIntervalMining", 0);
        try
        {
            var waiting = "";
            await Stack.Eventually("a settlement waiting to be mined", SettleTimeout, async () =>
            {
                waiting = await _stack.AnvilAsync("txpool_content");
                if (Mentions(waiting, tenant)) return true;
                // Let anybody else's settlement through: only one is sent at a time. Mining
                // an empty queue could take in this tenant's, sent just after the look above.
                if (waiting.Contains(_stack.EscrowAddress[2..], StringComparison.OrdinalIgnoreCase))
                    await _stack.AnvilAsync("evm_mine");
                return false;
            });
            await tenant.SendWithdrawAllAsync(2 * HighestGasPrice(waiting));
            await _stack.AnvilAsync("evm_mine");
        }
        finally
        {
            await _stack.AnvilAsync("evm_setIntervalMining", 1);
        }
        Assert.Equal(0m, await _stack.GetEscrowBalanceAsync(tenant.Address));

        // The settlement transaction itself succeeds, but it did not pay this
        // tenant's line. Give the orchestrator time for a few more runs.
        await Task.Delay(TimeSpan.FromSeconds(20));
        var skipped = (await tenant.GetUsageAsync(vmId)).Where(u => !IsSettled(u)).ToList();
        Assert.NotEmpty(skipped);

        // Money is back: what was skipped is paid after all, and only once.
        var paidBefore = (await tenant.GetUsageAsync(vmId)).Where(IsSettled).Sum(Cost);
        await tenant.DepositAsync(10m);
        await tenant.DeleteVmAsync(vmId);
        var usage = await WaitUntilAllSettledAsync(tenant, vmId);

        Assert.True(usage.Sum(Cost) >= paidBefore + skipped.Sum(Cost), "a skipped charge disappeared");
        var after = usage.Sum(Cost) - paidBefore;
        AssertPaid(after, 10m - await _stack.GetEscrowBalanceAsync(tenant.Address), SettlementTxs(usage).Count);
    }

    [Fact]
    public async Task A_payment_the_ledger_does_not_know_is_noticed()
    {
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        var before = await LedgerDifferenceAsync(admin);

        // Settle 1 USDC behind the orchestrator's back, with its own key.
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        await admin.SettleDirectlyAsync(tenant.Address, 1m);

        await Stack.Eventually("the check to notice the payment", SettleTimeout, async () =>
            await LedgerDifferenceAsync(admin) == before - 1m);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    /// <summary>Settled according to the ledger, minus settled according to the contract.</summary>
    private static async Task<decimal> LedgerDifferenceAsync(Tenant admin)
    {
        using var api = admin.Api();
        JsonElement check = default;
        await Stack.Eventually("a ledger check", SettleTimeout, async () =>
        {
            // No "data" until the first check has completed.
            var body = await Tenant.ReadAsync(await api.GetAsync("/api/payment/ledger-check"), "ledger check");
            return body.TryGetProperty("data", out check);
        });
        return check.GetProperty("difference").GetDecimal();
    }

    private static bool IsSettled(JsonElement charge) => charge.GetProperty("settled").GetBoolean();
    private static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

    private static HashSet<string> SettlementTxs(IEnumerable<JsonElement> usage) =>
        usage.Where(IsSettled).Select(u => u.GetProperty("settlementTxHash").GetString()!).ToHashSet();

    private static async Task<List<JsonElement>> WaitUntilAllSettledAsync(Tenant tenant, string vmId)
    {
        List<JsonElement> usage = new();
        await Stack.Eventually("every charge to be settled", SettleTimeout, async () =>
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

    private async Task AssertEscrowPaidAsync(Tenant tenant, decimal deposited, List<JsonElement> usage) =>
        AssertPaid(usage.Sum(Cost), deposited - await _stack.GetEscrowBalanceAsync(tenant.Address), SettlementTxs(usage).Count);

    /// <summary>
    /// The escrow paid out exactly what was charged. USDC has 6 decimals, so each
    /// settlement line may be up to one millionth lower (one tenant has at most two
    /// lines in a transaction: the node operator and a template author).
    /// </summary>
    private static void AssertPaid(decimal charged, decimal paid, int transactions) =>
        Assert.InRange(charged - paid, 0m, 0.000002m * transactions);

    private static BigInteger HighestGasPrice(string transactions) =>
        Regex.Matches(transactions, "\"(?:gasPrice|maxFeePerGas)\":\\s*\"(0x[0-9a-fA-F]+)\"")
            .Max(m => new HexBigInteger(m.Groups[1].Value).Value);

    // Addresses appear in a transaction's input data as bare lowercase hex.
    private static bool Mentions(string transactions, Tenant tenant) =>
        transactions.Contains(tenant.Address[2..].ToLowerInvariant(), StringComparison.Ordinal);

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
