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
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();

        // Ports are opened to this address, so it must never be a made-up one.
        var network = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("networkConfig");
        Assert.True(network.GetProperty("isIpAssigned").GetBoolean() || Address(network) is null,
            "the VM has an address that its node didn't report");
        await Stack.Eventually("the VM's address from its node", VmTimeout, async () =>
            Address((await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("networkConfig")) is not null);

        var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        var nodeId = vm.GetProperty("nodeId").GetString();
        Assert.False(string.IsNullOrEmpty(nodeId), "running VM has no node");

        // A tenant sees which node hosts the VM, never the node's internal record
        // (its credential hash, token id, operator wallet, obligations...).
        var hostNode = (await tenant.GetVmAsync(vmId)).GetProperty("hostNode");
        Assert.Equal(nodeId, hostNode.GetProperty("id").GetString());
        foreach (var field in new[] { "apiKeyHash", "currentJti", "walletAddress", "sshCaPublicKey", "systemVmObligations", "machineId" })
            Assert.False(hostNode.TryGetProperty(field, out _), $"VM details expose the host node's {field}");

        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}"), "delete VM");
        await tenant.WaitForVmAsync(vmId, VmStatus.Deleted, VmTimeout);
    }

    private static string? Address(JsonElement network) =>
        network.TryGetProperty("privateIp", out var ip) ? ip.GetString() : null;
}
