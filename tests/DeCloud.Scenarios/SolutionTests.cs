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
        check = await CheckAsync(api, [New("vm-a"), New("vm-b"), New("vm-c")], Rule("different-nodes", "vm-a", "vm-b", "vm-c"));
        AssertStuck(check, "Each on a node of its own: vm-a, vm-b, vm-c");
        check = await CheckAsync(api, [New("web"), New("db")], Rule("same-node", "web", "db"), Rule("different-nodes", "web", "db"));
        AssertStuck(check, "Rule between VMs");

        // One VM's own rule rules out every node; the other one is fine and says nothing.
        check = await CheckAsync(api, [New("web"), New("db", constraints: [NotHere])]);
        AssertStuck(check, "node.locality.country");
        Assert.Empty(Part(check, "web").GetProperty("problems").EnumerateArray());

        // Each of three fits on its own, and two do next to each other, but not all three.
        await NodesReportAsync();
        var free = await FreeMemoryAsync();
        var big = free.Max() / 2 / Gb + 1; // just more than half
        Assert.True(free.Count(f => f / Gb > big) == 2, $"the nodes are too different or too full for this test: {string.Join(", ", free)}");
        Assert.True(Fits(await CheckAsync(api, [New("vm-a", big), New("vm-b", big)])));
        AssertStuck(await CheckAsync(api, [New("vm-a", big), New("vm-b", big), New("vm-c", big)]), "emory");
        AssertStuck(await CheckAsync(api, [New("vm-a", big), New("vm-b", big)], Rule("same-node", "vm-a", "vm-b")), "emory");

        var vms = (await Tenant.ReadAsync(await api.GetAsync("/api/vms"), "VMs")).GetProperty("data").GetProperty("items");
        Assert.Equal(0, vms.GetArrayLength());
        Assert.Equal(free.Sum(), (await FreeMemoryAsync()).Sum());
    }

    [Fact]
    public async Task The_credit_must_last_for_all_vms_together()
    {
        var rich = await Tenant.ReadyWithCreditsAsync(_stack, 5m);
        using var richApi = rich.Api();
        var perHour = (await CheckAsync(richApi, [New("vm-a")])).GetProperty("hourlyRate").GetDecimal();

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, Math.Round(perHour * 2 / 60 * 1.5m, 6)); // lasts two minutes for one and a half
        using var api = tenant.Api();
        Assert.False((await CheckAsync(api, [New("vm-a")])).TryGetProperty("creditRefusal", out _));
        var check = await CheckAsync(api, [New("vm-a"), New("vm-b")]);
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
        AssertStuck(await CheckAsync(api, [New("vm-a", memoryGb: -100), New("vm-b")]), "at least 1 CPU core");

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

    [Fact]
    public async Task Applying_a_solution_does_what_was_shown_and_only_once()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        var web = await tenant.CreateSmallVmAsync();
        var node = (await tenant.WaitForVmAsync(web, VmStatus.Running, Timeout)).GetProperty("nodeId").GetString()!;
        var (url, _) = await SaveAsync(api,
            [new { name = "web", vmId = web, change = new { memoryBytes = 2 * Gb } }, New("db"), New("spare")],
            Rule("same-node", "web", "db"), Rule("different-nodes", "web", "spare"));
        var shown = await ShownAsync(api, url);

        // Not for more money, not on other nodes, not from an old tab: then nothing starts at all.
        foreach (var other in new[]
                 {
                     shown with { HourlyRate = shown.HourlyRate - 0.000001m },
                     shown with { Nodes = shown.Nodes.ToDictionary(n => n.Key, _ => node) },
                     shown with { Revision = shown.Revision + 1 },
                 })
            Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsJsonAsync(url + "/apply", other)).StatusCode);
        Assert.Equal(1, await VmCountAsync(api));

        // Twice at the same moment does it once.
        var answers = await Task.WhenAll(api.PostAsJsonAsync(url + "/apply", shown), api.PostAsJsonAsync(url + "/apply", shown));
        var done = Assert.Single(answers, a => a.IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, Assert.Single(answers, a => a != done).StatusCode);
        var results = (await Tenant.ReadAsync(done, "apply")).GetProperty("data").GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(["resize", "create", "create"], results.Select(r => r.GetProperty("action").GetString()));
        Assert.All(results, r => Assert.False(r.TryGetProperty("problem", out _), r.ToString()));
        Assert.Equal(3, await VmCountAsync(api));
        var db = results[1].GetProperty("vmId").GetString()!;
        var spare = results[2].GetProperty("vmId").GetString()!;
        Assert.Equal(node, (await tenant.WaitForVmAsync(db, VmStatus.Running, Timeout)).GetProperty("nodeId").GetString());
        Assert.NotEqual(node, (await tenant.WaitForVmAsync(spare, VmStatus.Running, Timeout)).GetProperty("nodeId").GetString());

        // Once the web VM has its new size, nothing is left to be done, and the passwords are kept nowhere.
        await Stack.Eventually("the solution to be done", Timeout, async () =>
        {
            var view = await ViewAsync(api, url);
            return view.GetProperty("health").GetProperty("healthy").GetBoolean() &&
                   view.GetProperty("solution").GetProperty("parts").EnumerateArray().All(p => !p.TryGetProperty("change", out _) && !p.TryGetProperty("new", out _));
        });
        Assert.Equal(2 * Gb, (await tenant.GetVmAsync(web)).GetProperty("vm").GetProperty("spec").GetProperty("memoryBytes").GetInt64());
        var password = results[1].GetProperty("password").GetString()!;
        Assert.DoesNotContain(password, (await ViewAsync(api, url)).ToString());
        shown = await ShownAsync(api, url);
        Assert.Equal(0, (await Tenant.ReadAsync(await api.PostAsJsonAsync(url + "/apply", shown), "apply again"))
            .GetProperty("data").GetProperty("results").GetArrayLength());

        // Made the last time, but the orchestrator stopped before it was noted down: found again, not made twice.
        var halfway = new { name = "Halfway", parts = new object[] { new { name = "db", @new = new { vmId = db, spec = Spec(1, null) } }, New("late") } };
        var (second, _) = await SaveAsync(api, halfway.parts);
        results = (await Tenant.ReadAsync(await api.PostAsJsonAsync(second + "/apply", await ShownAsync(api, second)), "apply the rest"))
            .GetProperty("data").GetProperty("results").EnumerateArray().ToList();
        Assert.Equal("late", Assert.Single(results).GetProperty("name").GetString());
        Assert.Equal(4, await VmCountAsync(api));
        Assert.Equal(2, (await Tenant.ReadAsync(await api.GetAsync("/api/solutions?vmId=" + db), "solutions of a VM")).GetProperty("data").GetArrayLength());

        foreach (var vm in new[] { web, db, spare, results[0].GetProperty("vmId").GetString()! }) await tenant.DeleteVmAsync(vm);
    }

    [Fact]
    public async Task A_private_connection_comes_up_follows_a_move_and_goes_with_its_line()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        object[] apart = [Rule("different-nodes", "web", "db")];
        object[] line = [new { from = "web", to = "db", port = 5432 }];
        object Design(JsonElement solution, object[] rules, object[] lines) => new
        {
            name = "Test", parts = solution.GetProperty("parts"), rules, lines, revision = solution.GetProperty("revision").GetInt32(),
        };
        async Task<JsonElement> VmAsync(string id) => (await tenant.GetVmAsync(id)).GetProperty("vm");
        static List<JsonElement> Ports(JsonElement vm) => vm.TryGetProperty("directAccess", out var access)
            ? access.GetProperty("portMappings").EnumerateArray().Where(p => p.GetProperty("vmPort").GetInt32() == 51871).ToList() : [];

        foreach (var (lines, reason) in new (object[], string)[]
                 {
                     ([new { from = "web", to = "cache", port = 1 }], "names cache, which is not in this solution"),
                     ([new { from = "web", to = "web", port = 1 }], "a private connection to itself"),
                     ([new { from = "web", to = "db", port = 0 }], "a port from 1 to 65535"),
                     ([new { from = "web", to = "db", port = 1, protocol = "accept; drop" }], "tcp or udp"),
                 })
        {
            using var refused = await api.PostAsJsonAsync("/api/solutions", new { name = "Bad", parts = new[] { New("web"), New("db") }, lines });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains(reason, await refused.Content.ReadAsStringAsync());
        }

        var view = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions",
            new { name = "Test", parts = new[] { New("web"), New("db") }, rules = apart, lines = line }), "save")).GetProperty("data");
        var url = "/api/solutions/" + view.GetProperty("solution").GetProperty("id").GetString();
        Assert.Equal("planned", State(view));
        var made = (await Tenant.ReadAsync(await api.PostAsJsonAsync(url + "/apply", await ShownAsync(api, url)), "apply"))
            .GetProperty("data").GetProperty("results").EnumerateArray().Select(r => r.GetProperty("vmId").GetString()!).ToList();
        var (web, db) = (made[0], made[1]);
        await UpAsync("the connection to be up");

        // The called VM opened the door for it, and nothing else. It isn't among the ports that its owner manages.
        var (webVm, dbVm) = (await VmAsync(web), await VmAsync(db));
        Assert.Empty(Ports(webVm));
        Assert.Single(Ports(dbVm));
        Assert.All(new[] { webVm, dbVm }, vm => Assert.False(vm.GetProperty("ingressConfig").GetProperty("defaultSubdomainEnabled").GetBoolean()));
        Assert.DoesNotContain("51871", await (await api.GetAsync($"/api/vms/{db}/direct-access")).Content.ReadAsStringAsync());
        var address = dbVm.GetProperty("lines").GetProperty("address").GetString();

        // Together on one node: one of them moves, and the connection comes back with the same address.
        var solution = (await ViewAsync(api, url)).GetProperty("solution");
        await Tenant.ReadAsync(await api.PutAsJsonAsync(url, Design(solution, [Rule("same-node", "web", "db")], line)), "new rule");
        await Tenant.ReadAsync(await api.PostAsJsonAsync(url + "/apply", await ShownAsync(api, url)), "move");
        await Stack.Eventually("both on one node", TimeSpan.FromMinutes(5), async () =>
        {
            var (a, b) = (await VmAsync(web), await VmAsync(db));
            return a.GetProperty("nodeId").GetString() == b.GetProperty("nodeId").GetString() &&
                   !a.TryGetProperty("move", out _) && !b.TryGetProperty("move", out _);
        });
        await UpAsync("the connection to be up again");
        Assert.Equal(address, (await VmAsync(db)).GetProperty("lines").GetProperty("address").GetString());

        // Taken out of the design it stays until that is applied. Then nothing of it is left.
        solution = (await ViewAsync(api, url)).GetProperty("solution");
        await Tenant.ReadAsync(await api.PutAsJsonAsync(url, Design(solution, [Rule("same-node", "web", "db")], [])), "remove the line");
        Assert.Equal("leaving", State(await ViewAsync(api, url)));
        await Tenant.ReadAsync(await api.PostAsJsonAsync(url + "/apply", await ShownAsync(api, url)), "apply");
        await Stack.Eventually("nothing of it to be left", Timeout, async () =>
        {
            var (a, b) = (await VmAsync(web), await VmAsync(db));
            return !a.TryGetProperty("lines", out _) && !b.TryGetProperty("lines", out _) && Ports(b).Count == 0;
        });
        Assert.Empty((await ViewAsync(api, url)).GetProperty("health").GetProperty("lines").EnumerateArray());

        foreach (var vm in made) await tenant.DeleteVmAsync(vm);

        Task UpAsync(string what) => Stack.Eventually(what, Timeout, async () => State(await ViewAsync(api, url)) == "up");
        static string? State(JsonElement view) =>
            Assert.Single(view.GetProperty("health").GetProperty("lines").EnumerateArray().ToList()).GetProperty("state").GetString();
    }

    [Fact]
    public async Task Two_customers_who_apply_at_once_never_get_half_of_the_last_room_each()
    {
        await NodesReportAsync();
        var big = (await FreeMemoryAsync()).Max() / 2 / Gb + 1; // one fits on a node, two don't
        var tenants = await Task.WhenAll(Tenant.ReadyWithCreditsAsync(_stack, 25m), Tenant.ReadyWithCreditsAsync(_stack, 25m));
        var asked = await Task.WhenAll(tenants.Select(async tenant =>
        {
            var api = tenant.Api();
            var (url, _) = await SaveAsync(api, [New("vm-a", big), New("vm-b", big)]);
            return (Api: api, Url: url, Shown: await ShownAsync(api, url));
        }));

        var answers = await Task.WhenAll(asked.Select(a => a.Api.PostAsJsonAsync(a.Url + "/apply", a.Shown)));
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], answers.Select(a => a.StatusCode).Order());
        var counts = await Task.WhenAll(asked.Select(a => VmCountAsync(a.Api)));
        Assert.Equal([0, 2], counts.Order());

        var winner = Array.IndexOf(counts, 2);
        foreach (var part in (await ViewAsync(asked[winner].Api, asked[winner].Url)).GetProperty("solution").GetProperty("parts").EnumerateArray())
        {
            var vm = part.GetProperty("vmId").GetString()!;
            await tenants[winner].WaitForVmAsync(vm, VmStatus.Running, Timeout);
            await tenants[winner].DeleteVmAsync(vm);
        }
    }

    [Fact]
    public async Task Vms_of_a_lost_node_come_back_only_where_the_rules_between_them_hold()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        var (url, _) = await SaveAsync(api,
            [New("web", copies: 1), New("db", copies: 1), New("main", copies: 1), New("spare", copies: 1)],
            Rule("same-node", "web", "db", "main"), Rule("different-nodes", "main", "spare"));
        var results = (await Tenant.ReadAsync(await api.PostAsJsonAsync(url + "/apply", await ShownAsync(api, url)), "apply"))
            .GetProperty("data").GetProperty("results").EnumerateArray().ToDictionary(r => r.GetProperty("name").GetString()!, r => r.GetProperty("vmId").GetString()!);
        foreach (var vm in results.Values) await tenant.WaitForVmAsync(vm, VmStatus.Running, Timeout);
        foreach (var vm in results.Values)
            await Stack.Eventually("the copy to be confirmed", TimeSpan.FromMinutes(4), () => ReplicationTests.IsConfirmedAsync(_stack, vm));

        // Three have to be together, and one of them not with the fourth. With one node left there is no such place.
        var other = await NodeOfAsync(tenant, results["spare"]);
        var host = await ReplicationTests.HostOfAsync(results["main"]);
        await SimNodes.FreezeAsync(host, true);
        try
        {
            await Stack.Eventually("the VMs to wait and say why", TimeSpan.FromMinutes(8), async () =>
                (await tenant.GetVmAsync(results["web"])).GetProperty("vm").TryGetProperty("statusMessage", out var text) &&
                text.GetString()!.Contains("The rules of its solution Test have to hold there too (On the same node: web, db, main)"));
            Assert.NotEqual(other, await NodeOfAsync(tenant, results["db"]));

            // Without that rule all three find one.
            var solution = (await ViewAsync(api, url)).GetProperty("solution");
            await Tenant.ReadAsync(await api.PutAsJsonAsync(url, new
            {
                name = "Test", parts = solution.GetProperty("parts"), rules = new[] { Rule("same-node", "web", "db", "main") },
                revision = solution.GetProperty("revision").GetInt32(),
            }), "remove a rule");
            foreach (var name in new[] { "web", "db", "main" })
                await Stack.Eventually($"{name} to run on the other node", TimeSpan.FromMinutes(3), async () =>
                    await NodeOfAsync(tenant, results[name]) == other &&
                    (await tenant.GetVmAsync(results[name])).GetProperty("vm").GetProperty("status").GetInt32() == (int)VmStatus.Running);
        }
        finally
        {
            await SimNodes.FreezeAsync(host, false);
        }
        Assert.True((await ViewAsync(api, url)).GetProperty("health").GetProperty("healthy").GetBoolean());

        // Back in use for the other tests, without what it still ran from before.
        foreach (var name in new[] { "web", "db", "main" })
            await Stack.Eventually($"the lost node to give up {name}", TimeSpan.FromMinutes(3), async () =>
                await SimNodes.CallAsync(host, "GET", $"/api/vms/{results[name]}") == null);
        await Stack.Eventually("a copy to be confirmed again", TimeSpan.FromMinutes(4), () => ReplicationTests.IsConfirmedAsync(_stack, results["web"]));
        foreach (var vm in results.Values) await tenant.DeleteVmAsync(vm);
    }

    // ── Designs ──────────────────────────────────────────────────────────────

    private static object Spec(long memoryGb, object[]? constraints, int copies = 0) => new
    {
        virtualCpuCores = 1, memoryBytes = memoryGb * Gb, diskBytes = 10 * Gb, replicationFactor = copies,
        qualityTier = (int)QualityTier.Burstable, constraints,
    };

    private static object New(string name, long memoryGb = 1, object[]? constraints = null, int copies = 0) =>
        new { name, @new = new { spec = Spec(memoryGb, constraints, copies) } };

    private static object Rule(string kind, params string[] parts) => new { kind, parts };

    private static async Task<(string Url, JsonElement View)> SaveAsync(HttpClient api, object[] parts, params object[] rules)
    {
        var view = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions", new { name = "Test", parts, rules }), "save")).GetProperty("data");
        return ("/api/solutions/" + view.GetProperty("solution").GetProperty("id").GetString(), view);
    }

    private static async Task<JsonElement> ViewAsync(HttpClient api, string url) =>
        (await Tenant.ReadAsync(await api.GetAsync(url), "solution")).GetProperty("data");

    private sealed record Shown(int Revision, Dictionary<string, string> Nodes, decimal HourlyRate, decimal TemplateFees);

    /// <summary>What the dry run of a saved solution says, as its owner agrees to it.</summary>
    private static async Task<Shown> ShownAsync(HttpClient api, string url)
    {
        var solution = (await ViewAsync(api, url)).GetProperty("solution");
        var check = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/solutions/check", solution), "check")).GetProperty("data");
        Assert.True(Fits(check), check.ToString());
        return new Shown(solution.GetProperty("revision").GetInt32(), Parts(check).ToDictionary(p => p.GetProperty("name").GetString()!, p => NodeId(p)!),
            check.GetProperty("hourlyRate").GetDecimal(), check.GetProperty("templateFees").GetDecimal());
    }

    private static async Task<int> VmCountAsync(HttpClient api) =>
        (await Tenant.ReadAsync(await api.GetAsync("/api/vms"), "VMs")).GetProperty("data").GetProperty("items").GetArrayLength();

    private static async Task<string?> NodeOfAsync(Tenant tenant, string vmId) =>
        (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("nodeId").GetString();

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

    /// <summary>The room of VMs that an earlier test deleted is free only once their node has reported again.</summary>
    private async Task NodesReportAsync()
    {
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        using var api = admin.Api();
        var start = DateTime.UtcNow;
        await Stack.Eventually("every node to report", TimeSpan.FromMinutes(1), async () =>
            (await Tenant.ReadAsync(await api.GetAsync("/api/nodes"), "nodes")).GetProperty("data").EnumerateArray()
                .All(n => n.GetProperty("lastHeartbeat").GetDateTime() > start));
    }

    private async Task<List<long>> FreeMemoryAsync()
    {
        using var http = _stack.NewClient();
        return (await Tenant.ReadAsync(await http.GetAsync("/api/marketplace/nodes"), "nodes"))
            .GetProperty("data").EnumerateArray().Select(n => n.GetProperty("availableMemoryBytes").GetInt64()).ToList();
    }
}
