using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Nethereum.Signer;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>A node's owner may ask for more than DeCloud's terms; a VM goes there only if its owner accepted that.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class NodeTermsTests
{
    private const string Conditions = "https://host.example/terms";
    private static readonly object None = new { forbidden = Array.Empty<string>() };

    private readonly Stack _stack;
    public NodeTermsTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_vm_only_goes_to_nodes_whose_terms_its_owner_accepted()
    {
        var owners = Tenant.NodeOwners(_stack);
        var nodes = new List<string>();
        foreach (var owner in owners)
        {
            await owner.SignInAsync();
            using var http = owner.Api();
            var all = (await Tenant.ReadAsync(await http.GetAsync("/api/nodes"), "nodes")).GetProperty("data");
            nodes.Add(all.EnumerateArray().Single(n => string.Equals(n.GetProperty("walletAddress").GetString(), owner.Address, StringComparison.OrdinalIgnoreCase))
                .GetProperty("id").GetString()!);
        }

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        try
        {
            await SetTermsAsync(owners[0], nodes[0], new { forbidden = new[] { "crypto-mining" } });
            await SetTermsAsync(owners[1], nodes[1], new { forbidden = new[] { "crypto-mining", "bulk-email" }, conditionsUrl = Conditions });

            // Nothing accepted: nowhere to go, and the customer is told what stands in the way.
            Assert.False((await CreateAsync(api, null)).IsSuccessStatusCode);
            Assert.False((await CreateAsync(api, null, nodes[0])).IsSuccessStatusCode);
            var preview = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms/scheduling/preview", new { qualityTier = "1", spec = Spec(null) }), "preview")).GetProperty("data");
            Assert.Equal(0, preview.GetProperty("eligible").GetInt32());
            Assert.Equal(2, preview.GetProperty("termsToAccept").GetArrayLength());

            // A template's author can't accept for whoever deploys it.
            var author = new Tenant(_stack);
            await author.SignInAsync();
            await author.AcceptTosAsync();
            var template = await author.PublishTemplateAsync(0, acceptedTerms: Accepting(["crypto-mining", "bulk-email"], [Conditions]));
            var deployed = await api.PostAsJsonAsync($"/api/marketplace/templates/{template}/deploy", new { vmName = "terms-test" });
            Assert.False(deployed.IsSuccessStatusCode);
            Assert.Contains("No suitable node", await deployed.Content.ReadAsStringAsync());

            // One of the two accepted: only that node, also when the other one is asked for.
            var mining = Accepting(["crypto-mining"], []);
            Assert.False((await CreateAsync(api, mining, nodes[1])).IsSuccessStatusCode);
            var vmId = (await Tenant.ReadAsync(await CreateAsync(api, mining), "create")).GetProperty("data").GetProperty("vmId").GetString()!;
            var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
            Assert.Equal(nodes[0], vm.GetProperty("nodeId").GetString());

            // The same rule for a move, until the owner accepts the rest. Nobody else can do that.
            async Task<JsonElement> OptionsAsync() => (await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/vms/{vmId}/migration/options", new { }), "options")).GetProperty("data");
            var options = await OptionsAsync();
            Assert.Equal(0, options.GetProperty("nodes").GetArrayLength());
            Assert.Equal(1, options.GetProperty("termsToAccept").GetArrayLength());
            Assert.False((await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", new { nodeId = nodes[1] })).IsSuccessStatusCode);

            var rest = Accepting(["bulk-email"], [Conditions]);
            var admin = Tenant.Admin(_stack);
            await admin.SignInAsync();
            using (var asAdmin = admin.Api())
                Assert.Equal(HttpStatusCode.Forbidden, (await asAdmin.PostAsJsonAsync($"/api/vms/{vmId}/accepted-terms", rest)).StatusCode);
            await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/accepted-terms", rest), "accept");
            options = await OptionsAsync();
            Assert.Equal(nodes[1], Assert.Single(options.GetProperty("nodes").EnumerateArray().ToList()).GetProperty("nodeId").GetString());
            Assert.Equal(0, options.GetProperty("termsToAccept").GetArrayLength());

            // New terms: the VM stays for now, and its owner has 24 hours.
            async Task<DateTime?> MoveAtAsync() => (await tenant.GetVmAsync(vmId)).GetProperty("vm")
                .TryGetProperty("moveForTermsAt", out var at) ? at.GetDateTime() : null;
            await SetTermsAsync(owners[0], nodes[0], new { forbidden = new[] { "gambling" } });
            await Stack.Eventually("the countdown", TimeSpan.FromSeconds(20), async () => await MoveAtAsync() != null);
            Assert.InRange((await MoveAtAsync())!.Value, DateTime.UtcNow.AddHours(23.9), DateTime.UtcNow.AddHours(24));
            var detail = await tenant.GetVmAsync(vmId);
            Assert.Equal((int)VmStatus.Running, detail.GetProperty("vm").GetProperty("status").GetInt32());
            Assert.Equal("gambling", detail.GetProperty("hostNode").GetProperty("terms").GetProperty("forbidden")[0].GetString());
            Assert.Equal(1, await VmsWithoutTermsAsync(owners[0], nodes[0]));

            // A new size on that node needs them too.
            var bigger = await api.PostAsJsonAsync($"/api/vms/{vmId}/migration",
                new { nodeId = nodes[0], size = new { virtualCpuCores = 2, memoryBytes = 1L << 30, diskBytes = 10L << 30 } });
            Assert.Contains("extra terms", await bigger.Content.ReadAsStringAsync());

            // Accepting them, or the owner of the node taking them back, ends the countdown.
            await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/accepted-terms", Accepting(["gambling"], [])), "accept");
            // At once: the owner goes back to their list and must not find the old warning there.
            var listed = (await Tenant.ReadAsync(await api.GetAsync("/api/vms?page=1&pageSize=20"), "list")).GetProperty("data").GetProperty("items")
                .EnumerateArray().Single(v => v.GetProperty("id").GetString() == vmId);
            Assert.False(listed.TryGetProperty("moveForTermsAt", out var left) && left.ValueKind != JsonValueKind.Null, "the list still has the countdown");
            Assert.Null(await MoveAtAsync());
            Assert.Equal(0, await VmsWithoutTermsAsync(owners[0], nodes[0]));
            await SetTermsAsync(owners[0], nodes[0], new { forbidden = new[] { "torrents" } });
            await Stack.Eventually("the next countdown", TimeSpan.FromSeconds(20), async () => await MoveAtAsync() != null);
            await SetTermsAsync(owners[0], nodes[0], None);
            await Stack.Eventually("no countdown without terms", TimeSpan.FromSeconds(20), async () => await MoveAtAsync() == null);

            // The time is over: while no node fits, the VM keeps running where it is. Then it moves.
            await SetTermsAsync(owners[1], nodes[1], new { forbidden = new[] { "torrents" } });
            await SetTermsAsync(owners[0], nodes[0], new { forbidden = new[] { "torrents" } });
            await Stack.Eventually("the last countdown", TimeSpan.FromSeconds(20), async () => await MoveAtAsync() != null);
            await SimNodes.EndTermsGraceAsync(_stack, vmId);
            await Stack.Eventually("the owner to be told that no node fits", TimeSpan.FromMinutes(1), async () =>
                (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("messages").EnumerateArray()
                    .Any(m => m.GetProperty("text").GetString()!.Contains("can't be moved yet")));
            vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            Assert.Equal(nodes[0], vm.GetProperty("nodeId").GetString());
            Assert.Equal((int)VmStatus.Running, vm.GetProperty("status").GetInt32());

            await SetTermsAsync(owners[1], nodes[1], new { forbidden = new[] { "crypto-mining" } }); // accepted at the start
            await Stack.Eventually("the move to begin", TimeSpan.FromMinutes(1), async () =>
                (await tenant.GetVmAsync(vmId)).GetProperty("vm").TryGetProperty("move", out _));
            var cancelled = await api.DeleteAsync($"/api/vms/{vmId}/migration");
            Assert.Contains("only stay if you accept", await cancelled.Content.ReadAsStringAsync());
            await Stack.Eventually("the VM to run on the other node", TimeSpan.FromMinutes(5), async () =>
                (await tenant.GetVmAsync(vmId)).GetProperty("vm") is var now && now.GetProperty("nodeId").GetString() == nodes[1] &&
                now.GetProperty("status").GetInt32() == (int)VmStatus.Running && !now.TryGetProperty("move", out _));
            await Stack.Eventually("no countdown there", TimeSpan.FromSeconds(20), async () => await MoveAtAsync() == null);

            // Behind the bell: each countdown once, that no node fitted once, and the move.
            Assert.Equal(3, (await tenant.NoticesAboutAsync("has new terms")).Count);
            Assert.Single(await tenant.NoticesAboutAsync("is over"));
            Assert.Single(await tenant.NoticesAboutAsync("now runs on node"));
            await tenant.DeleteVmAsync(vmId);
        }
        finally
        {
            for (var i = 0; i < nodes.Count; i++) await SetTermsAsync(owners[i], nodes[i], None);
        }
    }

    [Fact]
    public async Task Only_its_owner_sets_a_nodes_terms_and_they_survive_a_new_registration()
    {
        var wallet = EthECKey.GenerateKey();
        var node = new Operator(_stack, wallet: wallet);
        var (nodeId, _) = await node.RegisterAsync();
        var owner = new Tenant(_stack, wallet);
        await owner.SignInAsync();

        var stranger = new Tenant(_stack);
        await stranger.SignInAsync();
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        var terms = new { forbidden = new[] { "torrents", "torrents" }, conditionsUrl = Conditions };
        foreach (var other in new[] { stranger, admin })
        {
            using var http = other.Api();
            Assert.Equal(HttpStatusCode.Forbidden, (await http.PutAsJsonAsync($"/api/nodes/{nodeId}/terms", terms)).StatusCode);
        }

        using var api = owner.Api();
        foreach (var bad in new object[]
                 {
                     new { conditionsUrl = "http://host.example/terms" }, new { conditionsUrl = "javascript:alert(1)" },
                     new { conditionsUrl = "https://bank.example@evil.example/" }, new { conditionsUrl = "https://host.example/" + new string('a', 500) },
                     new { forbidden = new[] { "Everything" } }, new { forbidden = new[] { 99 } },
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await api.PutAsJsonAsync($"/api/nodes/{nodeId}/terms", bad)).StatusCode);

        await SetTermsAsync(owner, nodeId, terms);
        var (_, token) = await node.RegisterAsync();
        using (var anyone = stranger.Api())
        {
            var seen = (await Tenant.ReadAsync(await anyone.GetAsync($"/api/nodes/{nodeId}"), "node")).GetProperty("data").GetProperty("terms");
            Assert.Equal("torrents", Assert.Single(seen.GetProperty("forbidden").EnumerateArray().ToList()).GetString());
            Assert.Equal(Conditions, seen.GetProperty("conditionsUrl").GetString());
        }

        // `decloud terms` on the node itself: the same terms, and the names of all uses.
        using var asNode = _stack.NewClient(token);
        var own = await asNode.GetFromJsonAsync<JsonElement>("/api/nodes/me/terms");
        Assert.Equal("torrents", Assert.Single(own.GetProperty("forbidden").EnumerateArray().ToList()).GetString());
        Assert.Contains("bots", own.GetProperty("uses").EnumerateArray().Select(use => use.GetString()));
        Assert.Equal(HttpStatusCode.BadRequest, (await asNode.PutAsJsonAsync("/api/nodes/me/terms", new { conditionsUrl = "http://host.example/" })).StatusCode);
        own = await (await asNode.PutAsJsonAsync("/api/nodes/me/terms", new { forbidden = new[] { "bots" } })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("bots", Assert.Single(own.GetProperty("forbidden").EnumerateArray().ToList()).GetString());
        Assert.False(own.TryGetProperty("conditionsUrl", out _));
        using (var customer = stranger.Api())
            Assert.Equal(HttpStatusCode.Forbidden, (await customer.PutAsJsonAsync("/api/nodes/me/terms", terms)).StatusCode);

        await Tenant.ReadAsync(await asNode.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }), "deregister");
    }

    private static async Task<int> VmsWithoutTermsAsync(Tenant owner, string nodeId)
    {
        using var api = owner.Api();
        return (await Tenant.ReadAsync(await api.GetAsync($"/api/nodes/{nodeId}"), "own node"))
            .GetProperty("data").GetProperty("vmsWithoutTerms").GetInt32();
    }

    private static object Accepting(string[] forbidden, string[] conditionsUrls) => new { forbidden, conditionsUrls };

    private static object Spec(object? acceptedTerms) => new
    {
        virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, replicationFactor = 0, acceptedTerms,
    };

    private static Task<HttpResponseMessage> CreateAsync(HttpClient api, object? acceptedTerms, string? nodeId = null) =>
        api.PostAsJsonAsync("/api/vms", new { name = "terms-test", nodeId, spec = Spec(acceptedTerms) });

    private static async Task SetTermsAsync(Tenant owner, string nodeId, object terms)
    {
        using var api = owner.Api();
        await Tenant.ReadAsync(await api.PutAsJsonAsync($"/api/nodes/{nodeId}/terms", terms), "set terms");
    }
}
