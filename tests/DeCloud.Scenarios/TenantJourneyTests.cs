using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The basic tenant journey, end to end against the local stack:
/// new wallet → sign in → accept ToS → deposit USDC → VM runs on a node → VM deleted.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class TenantJourneyTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;

    public TenantJourneyTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Deposit_shows_up_in_the_tenant_balance()
    {
        var tenant = new Tenant(_stack);
        await tenant.SignInAsync();
        await tenant.AcceptTosAsync();

        Assert.Equal(0m, await tenant.GetBalanceAsync());

        await tenant.DepositAsync(25m);

        // The balance is read from the chain; give the orchestrator its one confirmation.
        await Stack.Eventually("deposited balance", TimeSpan.FromSeconds(30), async () =>
            await tenant.GetBalanceAsync() >= 25m);
    }

    [Fact]
    public async Task Vm_is_scheduled_runs_and_is_deleted()
    {
        var tenant = new Tenant(_stack);
        await tenant.SignInAsync();
        await tenant.AcceptTosAsync();
        await tenant.DepositAsync(25m);
        await Stack.Eventually("deposited balance", TimeSpan.FromSeconds(30), async () =>
            await tenant.GetBalanceAsync() >= 25m);

        using var api = tenant.Api();
        var created = await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            spec = new
            {
                virtualCpuCores = 1,
                memoryBytes = 1L * 1024 * 1024 * 1024,
                diskBytes = 10L * 1024 * 1024 * 1024,
            },
        }), "create VM");
        var vmId = created.GetProperty("data").GetProperty("vmId").GetString()!;

        JsonElement vm = default;
        await Stack.Eventually("VM to be Running", VmTimeout, async () =>
        {
            vm = await GetVmAsync(api, vmId);
            var status = (VmStatus)vm.GetProperty("status").GetInt32();
            Assert.NotEqual(VmStatus.Error, status);
            return status == VmStatus.Running;
        });
        var nodeId = vm.GetProperty("nodeId").GetString();
        Assert.False(string.IsNullOrEmpty(nodeId), "running VM has no node");

        // A tenant sees which node hosts the VM, never the node's internal record
        // (its credential hash, token id, operator wallet, obligations...).
        var detail = (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}"), "get VM"))
            .GetProperty("data");
        var hostNode = detail.GetProperty("hostNode");
        Assert.Equal(nodeId, hostNode.GetProperty("id").GetString());
        foreach (var field in new[] { "apiKeyHash", "currentJti", "walletAddress", "sshCaPublicKey", "systemVmObligations", "machineId" })
            Assert.False(hostNode.TryGetProperty(field, out _), $"VM details expose the host node's {field}");

        var deleted = await api.DeleteAsync($"/api/vms/{vmId}");
        await Tenant.ReadAsync(deleted, "delete VM");

        await Stack.Eventually("VM to be Deleted", VmTimeout, async () =>
        {
            var current = await GetVmAsync(api, vmId);
            return (VmStatus)current.GetProperty("status").GetInt32() == VmStatus.Deleted;
        });
    }

    private static async Task<JsonElement> GetVmAsync(HttpClient api, string vmId)
    {
        var body = await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}"), "get VM");
        return body.GetProperty("data").GetProperty("vm");
    }
}
