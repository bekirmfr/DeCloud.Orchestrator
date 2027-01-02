using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The basic tenant journey, end to end against the local stack:
/// new wallet → sign in → accept ToS → buy credits → VM runs on a node → VM deleted.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class TenantJourneyTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;

    public TenantJourneyTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Bought_credits_show_up_in_the_tenant_balance()
    {
        var tenant = new Tenant(_stack);
        await tenant.SignInAsync();
        await tenant.AcceptTosAsync();

        Assert.Equal(0m, await tenant.GetBalanceAsync());

        // No credit, no VM: the server refuses, not only the web page.
        using var api = tenant.Api();
        var refused = await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-no-credit",
            spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30 },
        });
        Assert.False(refused.IsSuccessStatusCode, "a VM was created without credit");
        Assert.Contains("INSUFFICIENT_BALANCE", await refused.Content.ReadAsStringAsync());

        await tenant.BuyCreditsAsync(25m);

        // The purchase is read from the chain; give the orchestrator its one confirmation.
        await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () =>
            await tenant.GetBalanceAsync() >= 25m);

        // Exactly what was paid, once, however often the chain is read again.
        await Task.Delay(TimeSpan.FromSeconds(10));
        Assert.Equal(25m, await tenant.GetBalanceAsync());

        // The buyer, and nobody else, finds the payment in their list.
        var purchase = Assert.Single(await tenant.GetPurchasesAsync());
        Assert.Equal(25m, purchase.GetProperty("credits").GetDecimal());
        Assert.Matches("^0x[0-9a-f]{64}$", purchase.GetProperty("txHash").GetString());
        var other = new Tenant(_stack);
        await other.SignInAsync();
        Assert.Empty(await other.GetPurchasesAsync());
    }

    [Fact]
    public async Task Customers_see_what_is_really_free_on_a_node()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync(); // 1 GB of memory
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        var nodeId = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("nodeId").GetString();

        using var api = tenant.Api();
        await Stack.Eventually("the same free numbers on the node's page and in the search", TimeSpan.FromMinutes(1), async () =>
        {
            var node = (await Tenant.ReadAsync(await api.GetAsync($"/api/nodes/{nodeId}"), "node")).GetProperty("data");
            var found = (await Tenant.ReadAsync(await api.GetAsync("/api/nodes/search"), "search")).GetProperty("data")
                .EnumerateArray().Single(n => n.GetProperty("nodeId").GetString() == nodeId);
            Assert.False(node.TryGetProperty("usedResources", out _)); // for its owner only
            Assert.Equal(found.GetProperty("capabilities").GetProperty("cpuModel").GetString(), node.GetProperty("cpuModel").GetString());
            long Of(string pool, string what) => node.GetProperty(pool).GetProperty(what).GetInt64();

            return Of("allocatedResources", "memoryBytes") - Of("freeResources", "memoryBytes") >= 1L << 30
                && Of("freeResources", "computePoints") == found.GetProperty("availableComputePoints").GetInt64()
                && Of("freeResources", "memoryBytes") == found.GetProperty("availableMemoryBytes").GetInt64()
                && Of("freeResources", "storageBytes") == found.GetProperty("availableStorageBytes").GetInt64();
        });
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task Only_whole_public_ssh_keys_are_accepted()
    {
        var tenant = new Tenant(_stack);
        await tenant.SignInAsync();
        using var api = tenant.Api();

        async Task<bool> Add(string publicKey) =>
            (await api.PostAsJsonAsync("/api/user/me/ssh-keys", new { name = "key", publicKey })).IsSuccessStatusCode;

        const string key = "AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g";
        Assert.True(await Add($"ssh-ed25519 {key} me: # laptop\n"));
        Assert.True(await Add("sk-ssh-ed25519@openssh.com AAAAGnNrLXNzaC1lZDI1NTE5QG9wZW5zc2guY29tAAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gAAAABHNzaDo= token"));

        // Twice, cut off, of another type than it says, and with something behind it.
        Assert.False(await Add($"ssh-ed25519 {key} the same"));
        Assert.False(await Add($"ssh-ed25519 {key[..^8]}"));
        Assert.False(await Add($"ssh-rsa {key}"));
        Assert.False(await Add($"ssh-ed25519 {key}\nruncmd: [reboot]"));
        Assert.False(await Add("sk-ssh-ed25519@example.com AAAAGnNrLXNzaC1lZDI1NTE5QG9wZW5zc2guY29tAAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gAAAABHNzaDo= token"));
        Assert.False(await Add("ssh-ed25519"));

        // Only the key itself goes into VMs. The fingerprint is the one of ssh-keygen -l.
        var saved = (await Tenant.ReadAsync(await api.GetAsync("/api/user/me/ssh-keys"), "keys")).GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(2, saved.Count);
        Assert.Equal($"ssh-ed25519 {key}", saved[0].GetProperty("publicKey").GetString());
        Assert.Equal("SHA256:mKqU+0K8OhKmA8bBQi9Rz0Q5l7/g160hIP+rJYSTNj4", saved[0].GetProperty("fingerprint").GetString());
    }

    [Fact]
    public async Task Vm_is_scheduled_runs_and_is_deleted()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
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

    [Fact]
    public async Task A_restarted_vm_reboots_and_never_counts_as_stopped()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();
        var before = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        JsonElement onNode = default;
        await Stack.Eventually("the VM to have booted on its node", VmTimeout, async () =>
            (onNode = await OnNodeAsync(vmId)).GetProperty("status").GetInt32() == (int)VmStatus.Running);
        var booted = onNode.GetProperty("startedAt").GetDateTime();

        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/action", new { action = 2 }), "restart VM"); // VmAction.Restart
        await Stack.Eventually("the VM to have booted again", VmTimeout, async () =>
            (onNode = await OnNodeAsync(vmId)).GetProperty("startedAt").GetDateTime() > booted
            && onNode.GetProperty("status").GetInt32() == (int)VmStatus.Running);

        // The page says "Restarting" until the node has seen the VM boot, then when it started.
        // Never stopped: a stop would have paused its billing and taken its web address away.
        JsonElement after = default;
        await Stack.Eventually("the restart to be finished", VmTimeout, async () =>
            !(after = (await tenant.GetVmAsync(vmId)).GetProperty("vm")).GetProperty("isRestarting").GetBoolean());
        Assert.Equal((int)VmStatus.Running, after.GetProperty("status").GetInt32());
        Assert.True(after.GetProperty("startedAt").GetDateTime() > before.GetProperty("startedAt").GetDateTime(), "the start time is old");
        Assert.False(after.TryGetProperty("stoppedAt", out var stopped) && stopped.ValueKind != JsonValueKind.Null,
            "the restart counted as a stop");

        // The log tells it in order, and the owner's dashboard gets the newest lines.
        var log = after.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("text").GetString()!).ToList();
        Assert.Equal(["The VM was created.", "The VM is running.", "Restarting the VM.", "The VM has restarted."],
            log.Where(text => text.StartsWith("The VM ") || text.StartsWith("Restarting")).ToArray());
        var newest = (await Tenant.ReadAsync(await api.GetAsync("/api/vms/activity?limit=1"), "recent activity")).GetProperty("data")[0];
        Assert.Equal((vmId, "The VM has restarted."), (newest.GetProperty("vmId").GetString(), newest.GetProperty("text").GetString()));

        // Nobody else sees it.
        var other = await Tenant.ReadyWithCreditsAsync(_stack, 1m);
        using var otherApi = other.Api();
        Assert.Equal(0, (await Tenant.ReadAsync(await otherApi.GetAsync("/api/vms/activity"), "recent activity")).GetProperty("data").GetArrayLength());
        await tenant.DeleteVmAsync(vmId);
    }

    /// <summary>The VM as its own node lists it.</summary>
    private static async Task<JsonElement> OnNodeAsync(string vmId)
    {
        foreach (var container in SimNodes.Containers)
            if (await SimNodes.CallAsync(container, "GET", $"/api/vms/{vmId}") is { } vm)
                return JsonDocument.Parse(vm).RootElement.Clone();
        throw new InvalidOperationException($"no node has VM {vmId}");
    }

    /// <summary>
    /// A node the tenant picks by hand gets the same size check as an automatic
    /// placement, and the tenant is told what doesn't fit.
    /// </summary>
    [Fact]
    public async Task A_vm_that_does_not_fit_on_the_chosen_node_is_refused_with_the_reason()
    {
        // The balance must cover an hour of it: a lack of credit is refused earlier.
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 500m);
        var vmId = await tenant.CreateSmallVmAsync();
        var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        var nodeId = vm.GetProperty("nodeId").GetString();

        using var api = tenant.Api();
        var refused = await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-too-big",
            nodeId,
            spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 1L << 40 }, // the node has 120 GB
        });
        Assert.False(refused.IsSuccessStatusCode, "a VM with a 1 TB disk was accepted by a node with 120 GB");
        Assert.Contains("Not enough room on the node", await refused.Content.ReadAsStringAsync());

        // The refused VM was never created: only the first one is listed.
        var vms = await Tenant.ReadAsync(await api.GetAsync("/api/vms"), "list VMs");
        Assert.Equal(1, vms.GetProperty("data").GetProperty("totalCount").GetInt32());

        await tenant.DeleteVmAsync(vmId);
    }

    /// <summary>
    /// Disk space is promised more than once, so the orchestrator can accept a VM that
    /// doesn't fit at the moment. The node measures, refuses, and the tenant reads why.
    /// </summary>
    [Fact]
    public async Task A_vm_its_node_has_no_room_for_ends_with_the_reason_and_costs_nothing()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 500m);
        using var api = tenant.Api();
        var created = await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-no-room",
            spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 125L << 30 }, // a node has 120 GB
        }), "create VM");
        var vmId = created.GetProperty("data").GetProperty("vmId").GetString()!;

        JsonElement vm = default;
        async Task<bool> RefusedAsync()
        {
            vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            return vm.GetProperty("status").GetInt32() == (int)VmStatus.Error &&
                vm.GetProperty("statusMessage").GetString()!.StartsWith("Not enough free disk space", StringComparison.Ordinal);
        }
        await Stack.Eventually("the refusal with its reason", VmTimeout, RefusedAsync);

        // Auto-resume (every 30 s) leaves it alone, so the reason stays.
        await Task.Delay(TimeSpan.FromSeconds(45));
        Assert.True(await RefusedAsync(), $"the reason was replaced: {vm.GetProperty("statusMessage")}");
        Assert.Empty(await tenant.GetUsageAsync(vmId));

        await tenant.DeleteVmAsync(vmId);
    }

    private static string? Address(JsonElement network) =>
        network.TryGetProperty("privateIp", out var ip) ? ip.GetString() : null;
}
