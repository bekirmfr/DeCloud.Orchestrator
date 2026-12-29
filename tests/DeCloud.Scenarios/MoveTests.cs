using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Moving a VM to the other node on purpose. The simulated nodes have no disks: that the files
/// are the same afterwards is for the network lab (dev/lab).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "migration")]
public sealed class MoveTests
{
    private static readonly TimeSpan MoveTimeout = TimeSpan.FromMinutes(3);
    private const int ClosedPort = 81;
    private static readonly object InSomeCountry = new { target = "node.locality.country", @operator = "not_in", value = new[] { "KP" } };

    private readonly Stack _stack;
    public MoveTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_vm_without_copies_moves_by_itself_and_keeps_its_ports()
    {
        var (tenant, vmId, from) = await RunningVmAsync(replicationFactor: 0);
        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.PostAsJsonAsync(
            $"/api/vms/{vmId}/direct-access/ports", new { vmPort = 5432, protocol = 0, label = "db" }), "open port");
        await Tenant.ReadAsync(await api.PatchAsJsonAsync(
            $"/api/central-ingress/vm/{vmId}/port", new { port = ClosedPort }), "web address's port");
        await AssertAddressLeadsToItsNodeAsync(api, vmId);

        // Nothing but the other node can be chosen, and its price is shown before.
        var options = (await Tenant.ReadAsync(await api.PostAsJsonAsync(
            $"/api/vms/{vmId}/migration/options", new { constraints = new[] { InSomeCountry } }), "options")).GetProperty("data");
        var option = Assert.Single(options.GetProperty("nodes").EnumerateArray().ToList());
        var to = option.GetProperty("nodeId").GetString();
        Assert.NotEqual(from, to);

        await StartMoveAsync(api, vmId, new { constraints = new[] { InSomeCountry }, nodeId = to });
        var vm = await WaitUntilMovedAsync(tenant, vmId, to!);

        Assert.Equal(option.GetProperty("hourlyRate").GetDecimal(), vm.GetProperty("billingInfo").GetProperty("hourlyRateCrypto").GetDecimal());
        Assert.Equal("node.locality.country", Assert.Single(vm.GetProperty("spec").GetProperty("constraints").EnumerateArray().ToList())
            .GetProperty("target").GetString());

        Assert.Single(await tenant.NoticesAboutAsync("now runs on node"));

        // The port is open again there, and the old node has deleted its own VM.
        await Stack.Eventually("the port to be open again", TimeSpan.FromMinutes(2), async () =>
            (await VmAsync(tenant, vmId)).GetProperty("directAccess").GetProperty("portMappings").EnumerateArray()
                .Any(p => p.GetProperty("vmPort").GetInt32() == 5432 && p.GetProperty("publicPort").GetInt32() > 0));
        await Stack.Eventually("the old node to delete its VM", TimeSpan.FromMinutes(2), async () => await HostsAsync(vmId) == 1);
        Assert.Equal((int)VmStatus.Running, (await VmAsync(tenant, vmId)).GetProperty("status").GetInt32());
        await AssertAddressLeadsToItsNodeAsync(api, vmId);

        // The copy was only for the move.
        using var anyone = _stack.NewClient();
        Assert.Equal(0, (await anyone.GetFromJsonAsync<JsonElement>($"/api/blockstore/audit/{vmId}")).GetProperty("version").GetInt32());

        // So a later move starts from nothing again.
        await StartMoveAsync(api, vmId, new { constraints = Array.Empty<object>(), nodeId = from });
        await WaitUntilMovedAsync(tenant, vmId, from);
        await Stack.Eventually("the other node to delete its VM", TimeSpan.FromMinutes(2), async () => await HostsAsync(vmId) == 1);
        await AssertAddressLeadsToItsNodeAsync(api, vmId);

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_move_waits_for_its_owner_who_can_still_cancel_it()
    {
        var (tenant, vmId, from) = await RunningVmAsync(replicationFactor: 1);
        using var api = tenant.Api();

        await StartMoveAsync(api, vmId, new { whenISaySo = true });
        await WaitForStepAsync(tenant, vmId, "Ready");
        Assert.False((await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", new { })).IsSuccessStatusCode); // one at a time
        using (var stranger = (await Tenant.ReadyWithCreditsAsync(_stack, 1m)).Api())
            Assert.Equal(HttpStatusCode.Forbidden, (await stranger.DeleteAsync($"/api/vms/{vmId}/migration")).StatusCode);

        await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}/migration"), "cancel");
        var vm = await VmAsync(tenant, vmId);
        Assert.False(IsMoving(vm));
        Assert.Equal((int)VmStatus.Running, vm.GetProperty("status").GetInt32());
        Assert.Equal(from, vm.GetProperty("nodeId").GetString());

        await StartMoveAsync(api, vmId, new { whenISaySo = true });
        await WaitForStepAsync(tenant, vmId, "Ready");
        await Tenant.ReadAsync(await api.PostAsync($"/api/vms/{vmId}/migration/switch", null), "switch over");
        vm = await WaitUntilMovedAsync(tenant, vmId);
        Assert.NotEqual(from, vm.GetProperty("nodeId").GetString());

        // The owner heard each time that the VM waits for them. Cancelling is no failure.
        await Stack.Eventually("the notice of the move", TimeSpan.FromSeconds(10), async () =>
            (await tenant.NoticesAboutAsync("now runs on node")).Count == 1);
        Assert.Equal(2, (await tenant.NoticesAboutAsync("is ready to move")).Count);
        Assert.Empty(await tenant.NoticesAboutAsync("could not be moved"));

        // Its copy is now on the node that it left.
        await Stack.Eventually("the copy to be confirmed", MoveTimeout, async () =>
        {
            using var anyone = _stack.NewClient();
            return (await anyone.GetFromJsonAsync<JsonElement>($"/api/blockstore/audit/{vmId}"))
                .GetProperty("chunksWithSufficientProviders").GetInt32() > 0;
        });
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_vm_starts_again_where_it_was_if_the_new_node_is_lost_while_it_is_down()
    {
        var (tenant, vmId, from) = await RunningVmAsync(replicationFactor: 0);
        using var api = tenant.Api();
        await StartMoveAsync(api, vmId, new { whenISaySo = true });
        await WaitForStepAsync(tenant, vmId, "Ready");
        var listed = (await Tenant.ReadAsync(await api.GetAsync("/api/vms"), "list")).GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(v => v.GetProperty("id").GetString() == vmId);
        Assert.Equal("Ready", listed.GetProperty("move").GetProperty("step").GetString());

        var oldNode = await HostOfAsync(vmId);
        var newNode = SimNodes.Containers.Single(c => c != oldNode);
        await Tenant.ReadAsync(await api.PostAsync($"/api/vms/{vmId}/migration/switch", null), "switch over");
        await Stack.Eventually("the VM to be shut down", MoveTimeout, async () =>
            (await VmAsync(tenant, vmId)).GetProperty("status").GetInt32() is (int)VmStatus.Stopping or (int)VmStatus.Stopped);
        await SimNodes.FreezeAsync(newNode, true);
        try
        {
            await Stack.Eventually("the move to be given up", TimeSpan.FromMinutes(4),
                async () => !IsMoving(await VmAsync(tenant, vmId)));
            await Stack.Eventually("the VM to run again", MoveTimeout, async () =>
                (await VmAsync(tenant, vmId)).GetProperty("status").GetInt32() == (int)VmStatus.Running);
            Assert.Equal(from, (await VmAsync(tenant, vmId)).GetProperty("nodeId").GetString());
        }
        finally
        {
            await SimNodes.FreezeAsync(newNode, false);
        }

        // What the new node made of it, if anything, goes away.
        await Stack.Eventually("one node to have the VM", MoveTimeout, async () => await HostsAsync(vmId) == 1);
        Assert.Single(await tenant.NoticesAboutAsync("could not be moved"));
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_vm_whose_node_breaks_its_rules_is_moved_without_being_asked()
    {
        var (tenant, vmId, from) = await RunningVmAsync(replicationFactor: 0);

        await SimNodes.RunOrchestratorAsync(false);
        await SimNodes.FlagNonCompliantAsync(vmId);
        await SimNodes.RunOrchestratorAsync(true);
        using var http = _stack.NewClient();
        await Stack.Eventually("the orchestrator to be back", TimeSpan.FromMinutes(1), async () =>
        {
            try { return (await http.GetAsync("/health")).IsSuccessStatusCode; }
            catch (HttpRequestException) { return false; }
        });

        await Stack.Eventually("the VM to run on the other node", MoveTimeout, async () =>
            await VmAsync(tenant, vmId) is var vm && vm.GetProperty("nodeId").GetString() != from &&
            vm.GetProperty("status").GetInt32() == (int)VmStatus.Running && !IsMoving(vm));
        Assert.False((await VmAsync(tenant, vmId)).TryGetProperty("nonCompliantSince", out _));
        await tenant.DeleteVmAsync(vmId);
    }

    private async Task<(Tenant Tenant, string VmId, string NodeId)> RunningVmAsync(int replicationFactor)
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 1, memoryGb: 1, replicationFactor);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the VM's address", TimeSpan.FromMinutes(1), async () =>
            (await VmAsync(tenant, vmId)).GetProperty("networkConfig").TryGetProperty("privateIp", out _));
        return (tenant, vmId, (await VmAsync(tenant, vmId)).GetProperty("nodeId").GetString()!);
    }

    /// <summary>
    /// The VM's web address, through Caddy. It is set to a port that no VM may use: the node that
    /// has the VM refuses the port, any other node doesn't know the VM.
    /// </summary>
    private async Task AssertAddressLeadsToItsNodeAsync(HttpClient api, string vmId)
    {
        var ingress = await Tenant.ReadAsync(await api.GetAsync($"/api/central-ingress/vm/{vmId}"), "web address");
        using var browser = _stack.NewBrowser();
        using var answer = await browser.GetAsync(ingress.GetProperty("data").GetProperty("defaultUrl").GetString());
        Assert.Contains($"Port {ClosedPort} is not allowed", await answer.Content.ReadAsStringAsync());
    }

    private static async Task StartMoveAsync(HttpClient api, string vmId, object request) =>
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", request), "start the move");

    private static async Task<JsonElement> VmAsync(Tenant tenant, string vmId) => (await tenant.GetVmAsync(vmId)).GetProperty("vm");

    private static bool IsMoving(JsonElement vm) =>
        vm.TryGetProperty("move", out _);

    private static Task WaitForStepAsync(Tenant tenant, string vmId, string step) =>
        Stack.Eventually($"the move to be at {step}", MoveTimeout, async () =>
            await VmAsync(tenant, vmId) is var vm && IsMoving(vm) && vm.GetProperty("move").GetProperty("step").GetString() == step);

    private static async Task<JsonElement> WaitUntilMovedAsync(Tenant tenant, string vmId, string? to = null)
    {
        JsonElement vm = default;
        await Stack.Eventually("the VM to be moved", MoveTimeout, async () =>
        {
            vm = await VmAsync(tenant, vmId);
            return !IsMoving(vm);
        });
        var messages = string.Join(" | ", vm.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()));
        Assert.True(vm.GetProperty("status").GetInt32() == (int)VmStatus.Running &&
                    (to == null || vm.GetProperty("nodeId").GetString() == to), messages);
        return vm;
    }

    private static async Task<int> HostsAsync(string vmId)
    {
        var hosts = 0;
        foreach (var container in SimNodes.Containers)
            if (await SimNodes.CallAsync(container, "GET", $"/api/vms/{vmId}") != null) hosts++;
        return hosts;
    }

    private static async Task<string> HostOfAsync(string vmId)
    {
        foreach (var container in SimNodes.Containers)
            if (await SimNodes.CallAsync(container, "GET", $"/api/vms/{vmId}") != null) return container;
        throw new InvalidOperationException($"No node runs VM {vmId}");
    }
}
