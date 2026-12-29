using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>Several VMs as one: rules between them, placing them together, and a dry run that starts nothing.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "solutions")]
public sealed class SolutionTests
{
    private const long Gb = 1L << 30;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly object NotHere = new { target = "node.locality.country", @operator = "not_in", value = new[] { "NL" } };

    private readonly Stack _stack;
    public SolutionTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task The_dry_run_places_all_vms_together_and_starts_nothing()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();

        var check = await CheckAsync(api, [New("web"), New("db")]);
        Assert.True(Fits(check), check.ToString());
        Assert.All(Parts(check), p => Assert.Equal("create", p.GetProperty("action").GetString()));
        Assert.Equal(Parts(check).Sum(Rate), check.GetProperty("hourlyRate").GetDecimal());

        check = await CheckAsync(api, [New("web"), New("db")], Rule("same-node", "web", "db"));
        Assert.Single(Parts(check).Select(NodeId).Distinct());
        check = await CheckAsync(api, [New("web"), New("db")], Rule("different-nodes", "web", "db"), Rule("same-country", "web", "db"));
        Assert.Equal(2, Parts(check).Select(NodeId).Distinct().Count());

        // The stack has only two nodes for VMs.
        check = await CheckAsync(api, [New("a"), New("b"), New("c")], Rule("different-nodes", "a", "b", "c"));
        AssertStuck(check, "Each on a node of its own: a, b, c");
        check = await CheckAsync(api, [New("web"), New("db")], Rule("same-node", "web", "db"), Rule("different-nodes", "web", "db"));
        AssertStuck(check, "Rule between VMs");

        // One VM's own rule rules out every node; the other one is fine and says nothing.
        check = await CheckAsync(api, [New("web"), New("db", constraints: [NotHere])]);
        AssertStuck(check, "node.locality.country");
        Assert.Empty(Part(check, "web").GetProperty("problems").EnumerateArray());

        // Each of three fits on its own, and two do next to each other, but not all three.
        var free = await FreeMemoryAsync();
        var big = free.Max() / 2 / Gb + 1; // just more than half
        Assert.True(free.Count(f => f / Gb > big) == 2, $"the nodes are too different or too full for this test: {string.Join(", ", free)}");
        Assert.True(Fits(await CheckAsync(api, [New("a", big), New("b", big)])));
        AssertStuck(await CheckAsync(api, [New("a", big), New("b", big), New("c", big)]), "emory");
        AssertStuck(await CheckAsync(api, [New("a", big), New("b", big)], Rule("same-node", "a", "b")), "emory");

        var vms = (await Tenant.ReadAsync(await api.GetAsync("/api/vms"), "VMs")).GetProperty("data").GetProperty("items");
        Assert.Equal(0, vms.GetArrayLength());
        Assert.Equal(free.Sum(), (await FreeMemoryAsync()).Sum());
    }

    [Fact]
    public async Task The_credit_must_last_for_all_vms_together()
    {
        var rich = await Tenant.ReadyWithCreditsAsync(_stack, 5m);
        using var richApi = rich.Api();
        var perHour = (await CheckAsync(richApi, [New("a")])).GetProperty("hourlyRate").GetDecimal();

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, Math.Round(perHour * 2 / 60 * 1.5m, 6)); // lasts two minutes for one and a half
        using var api = tenant.Api();
        Assert.False((await CheckAsync(api, [New("a")])).TryGetProperty("creditRefusal", out _));
        var check = await CheckAsync(api, [New("a"), New("b")]);
        Assert.True(Fits(check));
        Assert.Contains("credits to run this for 2 minutes", check.GetProperty("creditRefusal").GetString());
    }

    [Fact]
    public async Task A_solution_with_running_vms_is_kept_and_says_what_is_wrong_with_it()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        var web = await tenant.CreateSmallVmAsync();
        var node = (await tenant.WaitForVmAsync(web, VmStatus.Running, Timeout)).GetProperty("nodeId").GetString()!;
        var db = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-db", nodeId = node, spec = new { virtualCpuCores = 1, memoryBytes = Gb, diskBytes = 10 * Gb, replicationFactor = 0 },
        }), "create VM")).GetProperty("data").GetProperty("vmId").GetString()!;
        await tenant.WaitForVmAsync(db, VmStatus.Running, Timeout);

        // Both on one node: a new one joins them there, and a bigger one stays there.
        object[] running = [new { name = "web", vmId = web }, new { name = "db", vmId = db, change = new { memoryBytes = 2 * Gb } }];
        var check = await CheckAsync(api, [.. running, New("cache")], Rule("same-node", "web", "db", "cache"));
        Assert.True(Fits(check), check.ToString());
        Assert.All(Parts(check), p => Assert.Equal(node, NodeId(p)));
        Assert.Equal(["none", "resize", "create"], Parts(check).Select(p => p.GetProperty("action").GetString()));

        // Apart: one of them has to move, and only one.
        object[] apart = [new { name = "web", vmId = web }, new { name = "db", vmId = db }];
        check = await CheckAsync(api, apart, Rule("different-nodes", "web", "db"));
        Assert.Equal(["move", "none"], Parts(check).Select(p => p.GetProperty("action").GetString()).Order());

        // The same design, saved: the rule is broken now, and that shows.
        var design = new { name = "Shop", parts = apart, rules = new[] { Rule("different-nodes", "web", "db") } };
        var saved = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions", design), "save")).GetProperty("data");
        var url = "/api/solutions/" + saved.GetProperty("solution").GetProperty("id").GetString();
        Assert.False(saved.GetProperty("health").GetProperty("healthy").GetBoolean());
        Assert.Contains("web, db", Assert.Single(saved.GetProperty("health").GetProperty("brokenRules").EnumerateArray().ToList()).GetString());

        // Without the rule all is well. An old tab can't bring it back.
        var changed = (await Tenant.ReadAsync(await api.PutAsJsonAsync(url, new { name = "Shop", parts = apart, revision = 1 }), "change")).GetProperty("data");
        Assert.True(changed.GetProperty("health").GetProperty("healthy").GetBoolean());
        using (var late = await api.PutAsJsonAsync(url, new { design.name, design.parts, design.rules, revision = 1 }))
            Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);

        // Nobody else sees it, or can put these VMs into theirs.
        var other = new Tenant(_stack);
        await other.SignInAsync();
        using (var theirs = other.Api())
        {
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync(url)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PutAsJsonAsync(url, new { name = "Mine", revision = 2 })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.DeleteAsync(url)).StatusCode);
            Assert.Contains("you have no such VM", await (await theirs.PostAsJsonAsync("/api/solutions", design)).Content.ReadAsStringAsync());
            var foreign = await CheckAsync(theirs, apart);
            Assert.False(Fits(foreign));
            Assert.DoesNotContain(node, foreign.ToString());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await _stack.NewClient().GetAsync(url)).StatusCode);

        // A deleted VM is missing in it. Deleting the solution leaves the other one alone.
        await tenant.DeleteVmAsync(db);
        var health = (await Tenant.ReadAsync(await api.GetAsync(url), "solution")).GetProperty("data").GetProperty("health");
        Assert.False(health.GetProperty("healthy").GetBoolean());
        Assert.Contains("was deleted", health.GetProperty("parts")[1].GetProperty("problem").GetString());
        await Tenant.ReadAsync(await api.DeleteAsync(url), "delete");
        Assert.Equal(0, (await Tenant.ReadAsync(await api.GetAsync("/api/solutions"), "list")).GetProperty("data").GetArrayLength());
        Assert.Equal((int)VmStatus.Running, (await tenant.GetVmAsync(web)).GetProperty("vm").GetProperty("status").GetInt32());
        await tenant.DeleteVmAsync(web);
    }

    [Fact]
    public async Task A_design_that_makes_no_sense_is_refused_and_a_template_is_pinned()
    {
        var tenant = new Tenant(_stack);
        await tenant.SignInAsync();
        await tenant.AcceptTosAsync();
        using var api = tenant.Api();
        async Task RefusedAsync(string reason, object[] parts, params object[] rules)
        {
            using var answer = await api.PostAsJsonAsync("/api/solutions", new { name = "Bad", parts, rules });
            Assert.Equal(HttpStatusCode.BadRequest, answer.StatusCode);
            Assert.Contains(reason, await answer.Content.ReadAsStringAsync());
        }

        await RefusedAsync("the same name", [New("web"), New("WEB")]);
        await RefusedAsync("which is not in this solution", [New("web")], Rule("same-node", "web", "db"));
        await RefusedAsync("at least two", [New("web")], Rule("same-node", "web", "web"));
        await RefusedAsync("either which VM", [new { name = "web" }]);
        await RefusedAsync("Unknown target", [New("web", constraints: [new { target = "node.nothing", @operator = "eq", value = "x" }])]);
        await RefusedAsync("at most 50 VMs", [.. Enumerable.Range(0, 51).Select(i => New("vm" + i))]);

        // Whatever is asked for the size, no other VM gets room from it.
        AssertStuck(await CheckAsync(api, [New("a", memoryGb: -100), New("b")]), "at least 1 CPU core");

        var templateId = await tenant.PublishTemplateAsync(0);
        var saved = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions", new
        {
            name = "Pinned",
            parts = new[] { new { name = "web", @new = new { templateId, spec = Spec(1, [NotHere]), environmentVariables = new Dictionary<string, string> { ["a.b"] = "$c" } } } },
        }), "save")).GetProperty("data").GetProperty("solution");
        var part = saved.GetProperty("parts")[0].GetProperty("new");
        Assert.Equal(1, part.GetProperty("templateVersion").GetInt32());

        // Read back from the database, everything is still there.
        var again = (await Tenant.ReadAsync(await api.GetAsync("/api/solutions/" + saved.GetProperty("id").GetString()), "solution"))
            .GetProperty("data").GetProperty("solution").GetProperty("parts")[0].GetProperty("new");
        Assert.Equal("$c", again.GetProperty("environmentVariables").GetProperty("a.b").GetString());
        Assert.Equal("NL", again.GetProperty("spec").GetProperty("constraints")[0].GetProperty("value")[0].GetString());
    }

    // ── Designs ──────────────────────────────────────────────────────────────

    private static object Spec(long memoryGb, object[]? constraints) => new
    {
        virtualCpuCores = 1, memoryBytes = memoryGb * Gb, diskBytes = 10 * Gb, replicationFactor = 0,
        qualityTier = (int)QualityTier.Burstable, constraints,
    };

    private static object New(string name, long memoryGb = 1, object[]? constraints = null) =>
        new { name, @new = new { spec = Spec(memoryGb, constraints) } };

    private static object Rule(string kind, params string[] parts) => new { kind, parts };

    // ── The dry run ──────────────────────────────────────────────────────────

    private static async Task<JsonElement> CheckAsync(HttpClient api, object[] parts, params object[] rules) =>
        (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions/check", new { name = "Test", parts, rules }), "check")).GetProperty("data");

    private static bool Fits(JsonElement check) => check.GetProperty("fits").GetBoolean();
    private static List<JsonElement> Parts(JsonElement check) => check.GetProperty("parts").EnumerateArray().ToList();
    private static JsonElement Part(JsonElement check, string name) => Parts(check).Single(p => p.GetProperty("name").GetString() == name);
    private static string? NodeId(JsonElement part) => part.GetProperty("nodeId").GetString();
    private static decimal Rate(JsonElement part) => part.GetProperty("hourlyRate").GetDecimal();

    private static void AssertStuck(JsonElement check, string reason)
    {
        Assert.False(Fits(check), check.ToString());
        Assert.Contains(Parts(check).SelectMany(p => p.GetProperty("problems").EnumerateArray()),
            p => p.GetProperty("reason").GetString()!.Contains(reason));
    }

    private async Task<List<long>> FreeMemoryAsync()
    {
        using var http = _stack.NewClient();
        return (await Tenant.ReadAsync(await http.GetAsync("/api/marketplace/nodes"), "nodes"))
            .GetProperty("data").EnumerateArray().Select(n => n.GetProperty("availableMemoryBytes").GetInt64()).ToList();
    }
}
