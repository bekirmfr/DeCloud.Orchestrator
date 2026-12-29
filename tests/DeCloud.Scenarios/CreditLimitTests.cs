using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Credit is the only limit on what a customer runs: it must last for a while at the price of
/// everything they run (two minutes on this stack: Billing__LowCreditWarning in dev/compose.yml).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "billing")]
public sealed class CreditLimitTests
{
    private const long Gb = 1L << 30;
    private const decimal SmallestAmount = 0.000001m; // USDC has 6 decimals
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);

    private readonly Stack _stack;
    public CreditLimitTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Six_vms_with_more_than_sixteen_cores_run_when_the_credit_allows_it()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 5m);
        var vmIds = new List<string>();
        for (var i = 0; i < 6; i++)
            vmIds.Add(VmId(await CreateAsync(tenant, cpuCores: 3)));
        foreach (var vmId in vmIds) await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Task.WhenAll(vmIds.Select(tenant.DeleteVmAsync));
    }

    [Fact]
    public async Task A_vm_is_created_and_started_only_if_the_credit_lasts_long_enough()
    {
        var needed = Math.Ceiling(await HourlyPriceAsync(cpuCores: 1) * 2 / 60 / SmallestAmount) * SmallestAmount;
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, needed - SmallestAmount);

        // Refused for the smallest amount, and the nodes have all their room again.
        var room = await FreeMemoryAsync();
        AssertTooLittleCredit(await CreateAsync(tenant));
        Assert.True(await FreeMemoryAsync() >= room, "a refused VM still takes room on a node");

        // Enough for one VM. Of two at the same moment, one gets it.
        await tenant.BuyCreditsAsync(SmallestAmount);
        await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () => await tenant.GetBalanceAsync() >= needed);
        var both = await Task.WhenAll(CreateAsync(tenant), CreateAsync(tenant));
        var vmId = VmId(Assert.Single(both, r => r.Status == HttpStatusCode.OK));
        var refused = Assert.Single(both, r => r.Status != HttpStatusCode.OK);
        AssertTooLittleCredit(refused);
        Assert.Contains("together with your other VMs", refused.Body);

        // It ran for a moment, so there is no longer enough to start it again.
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Stack.Eventually("the first charge", TimeSpan.FromMinutes(1), async () => await tenant.GetBalanceAsync() < needed);
        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/action", new { action = 1 }), "stop VM"); // VmAction.Stop
        await tenant.WaitForVmAsync(vmId, VmStatus.Stopped, VmTimeout);
        AssertTooLittleCredit(await AnswerAsync(await tenant.TryStartVmAsync(vmId)));

        // A stopped VM doesn't count: the new credit is enough for either of two, not for both.
        await tenant.BuyCreditsAsync(needed);
        await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () => await tenant.GetBalanceAsync() >= needed);
        var otherId = VmId(await CreateAsync(tenant));
        AssertTooLittleCredit(await AnswerAsync(await tenant.TryStartVmAsync(vmId)));
        await tenant.DeleteVmAsync(otherId);
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task With_little_credit_a_vm_moves_only_where_it_costs_no_more()
    {
        var needed = await HourlyPriceAsync(cpuCores: 1) * 2 / 60;
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, Math.Round(needed * 1.1m, 6));
        var vmId = VmId(await CreateAsync(tenant));
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        using var api = tenant.Api();
        async Task<(HttpStatusCode, string)> MoveAsync() => await AnswerAsync(await api.PostAsJsonAsync(
            $"/api/vms/{vmId}/migration", new { constraints = Array.Empty<object>(), whenISaySo = true }));

        // A bigger VM costs more on its own node too. Only more cores (+26%): other tests' VMs may still take room there.
        var nodeId = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("nodeId").GetString();
        AssertTooLittleCredit(await AnswerAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/migration",
            new { nodeId, size = new { virtualCpuCores = 4, memoryBytes = Gb, diskBytes = 10 * Gb } })));

        // Every node now asks more than the VM costs where it is.
        foreach (var node in SimNodes.Containers) await SetPriceAsync(node, cpuPerHour: 0.5m);
        try
        {
            AssertTooLittleCredit(await MoveAsync());
        }
        finally
        {
            foreach (var node in SimNodes.Containers) await SetPriceAsync(node, cpuPerHour: 0m); // the default again
        }

        await Stack.Eventually("the credit to get low", TimeSpan.FromMinutes(1), async () => await tenant.GetBalanceAsync() < needed);
        var (status, body) = await MoveAsync();
        Assert.True(status == HttpStatusCode.OK, body);
        await tenant.DeleteVmAsync(vmId);
    }

    private static object Spec(int cpuCores) => new
    {
        virtualCpuCores = cpuCores, memoryBytes = Gb, diskBytes = 10 * Gb, replicationFactor = 0,
        qualityTier = (int)QualityTier.Burstable,
        bandwidthTier = 3, // Unmetered. Most of the price: a cheaper VM is charged for less than once a minute
    };

    private static async Task<(HttpStatusCode Status, string Body)> CreateAsync(Tenant tenant, int cpuCores = 1)
    {
        using var api = tenant.Api();
        return await AnswerAsync(await api.PostAsJsonAsync("/api/vms",
            new { name = "scenario-" + Guid.NewGuid().ToString("N")[..8], spec = Spec(cpuCores) }));
    }

    private static async Task<(HttpStatusCode Status, string Body)> AnswerAsync(HttpResponseMessage response) =>
        (response.StatusCode, await response.Content.ReadAsStringAsync());

    private static string VmId((HttpStatusCode Status, string Body) created)
    {
        Assert.True(created.Status == HttpStatusCode.OK, created.Body);
        return JsonSerializer.Deserialize<JsonElement>(created.Body).GetProperty("data").GetProperty("vmId").GetString()!;
    }

    private static void AssertTooLittleCredit((HttpStatusCode Status, string Body) answer)
    {
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.True(answer.Body.Contains("INSUFFICIENT_BALANCE") && answer.Body.Contains("credits to run this for 2 minutes"), answer.Body);
    }

    private async Task<decimal> HourlyPriceAsync(int cpuCores)
    {
        using var http = _stack.NewClient();
        return (await Tenant.ReadAsync(await http.PostAsJsonAsync("/api/system/pricing/calculate", Spec(cpuCores)), "price"))
            .GetProperty("data").GetProperty("hourlyTotal").GetDecimal();
    }

    private async Task<long> FreeMemoryAsync()
    {
        using var http = _stack.NewClient();
        return (await Tenant.ReadAsync(await http.GetAsync("/api/marketplace/nodes"), "nodes"))
            .GetProperty("data").EnumerateArray().Sum(n => n.GetProperty("availableMemoryBytes").GetInt64());
    }

    /// <summary>As the node's operator: ask another price for CPU. Running VMs keep theirs.</summary>
    private async Task SetPriceAsync(string container, decimal cpuPerHour)
    {
        using var api = _stack.NewClient(await SimNodes.TokenAsync(container));
        var answer = await api.PatchAsJsonAsync("/api/nodes/me/pricing", new { cpuPerHour });
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
    }
}
