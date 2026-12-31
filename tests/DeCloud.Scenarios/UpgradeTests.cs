using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A running VM is brought to a newer version of its template. The simulated VMs have no inside:
/// a script takes a moment there, and one with "exit 1" in it fails. That real scripts run, and
/// that files come back, is for the network lab (dev/lab, recipe upgrade).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "upgrades")]
public sealed class UpgradeTests(Stack stack)
{
    private const int OldPort = 7101, NewPort = 7102;
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(3);

    [Fact]
    public async Task A_vm_goes_through_all_newer_versions_and_pays_no_fee_again()
    {
        var (author, templateId) = await PublishAsync(price: 1m);
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await DeployAsync(owner, templateId);
        using var api = owner.Api();
        Assert.Null(await OfferOrNoneAsync(api, vmId));

        await NewVersionAsync(author, templateId, "1.1.0", "", price: 3m);
        await NewVersionAsync(author, templateId, "1.2.0", "echo the way to 1.2.0", port: NewPort);
        Assert.Equal(2, (await owner.NoticesAboutAsync("You can upgrade your VM")).Count); // one per version

        var offer = await OfferAsync(api, vmId);
        Assert.Equal("1.0.0", offer.GetProperty("fromVersion").GetString());
        Assert.Equal(["", "echo the way to 1.2.0"], offer.GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("script").GetString()));
        Assert.False(offer.TryGetProperty("refusal", out _));
        Assert.True(offer.GetProperty("needsRestart").GetBoolean());

        // Scripts of somebody else run in the VM, so nobody but its owner starts them: not even its author or an administrator.
        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        foreach (var other in new[] { author, admin })
        {
            using var theirs = other.Api();
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync($"/api/vms/{vmId}/upgrade")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await UpgradeAsync(theirs, vmId, 3)).StatusCode);
            Assert.NotEqual(HttpStatusCode.OK, (await theirs.GetAsync($"/api/nodes/me/vms/{vmId}/upgrade")).StatusCode);
        }
        // Only to what the owner was shown.
        Assert.Equal(HttpStatusCode.Conflict, (await UpgradeAsync(api, vmId, 2)).StatusCode);

        await Tenant.ReadAsync(await UpgradeAsync(api, vmId, 3), "upgrade");
        Assert.Equal(HttpStatusCode.Conflict, (await UpgradeAsync(api, vmId, 3)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await api.PostAsJsonAsync($"/api/vms/{vmId}/action", new { action = 1 })).StatusCode);

        var vm = await EndAsync(owner, vmId);
        Assert.Equal("1.2.0", vm.GetProperty("templateVersion").GetString());
        Assert.False(vm.TryGetProperty("upgradeFailure", out _));
        Assert.Null(await OfferOrNoneAsync(api, vmId));
        // The owner is told once the new ports are open, a moment after the upgrade ended.
        await Stack.Eventually("the notice about the new version", Patience, async () =>
            (await owner.NoticesAboutAsync("now has version 1.2.0")).Count == 1);
        await Stack.Eventually("the port of the new version", Patience, async () =>
            PortsOf((await owner.GetVmAsync(vmId)).GetProperty("vm")).Contains(NewPort));

        // The old disk is kept for a week.
        var kept = Assert.Single(await SnapshotsAsync(api, vmId));
        Assert.InRange(kept.GetProperty("keptUntil").GetDateTime(), DateTime.UtcNow.AddDays(6), DateTime.UtcNow.AddDays(7));

        // The next start would charge the fee of the new version if it still seemed to be owed.
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/action", new { action = 1 }), "stop");
        await owner.WaitForVmAsync(vmId, VmStatus.Stopped, Patience);
        await Tenant.ReadAsync(await owner.TryStartVmAsync(vmId), "start");
        await owner.WaitForVmAsync(vmId, VmStatus.Running, Patience);
        var fee = Assert.Single(await owner.GetUsageAsync(vmId), u => u.GetProperty("kind").GetString() == "TemplateFee");
        Assert.Equal(1m, fee.GetProperty("cost").GetDecimal());

        await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}?snapshots=true"), "delete the VM");
    }

    [Fact]
    public async Task A_vm_gets_its_old_disk_back_if_the_script_fails_or_the_service_never_gets_ready()
    {
        var (author, templateId) = await PublishAsync(price: 0m);
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        using var api = owner.Api();
        var first = await DeployAsync(owner, templateId);

        await NewVersionAsync(author, templateId, "1.1.0", "exit 1");
        var second = await DeployAsync(owner, templateId);
        await FailsAsync(first, 2, "1.0.0", "The script to version 1.1.0 failed.", "simulated failure");

        await NewVersionAsync(author, templateId, "1.2.0", "echo fine", command: "false");
        await FailsAsync(second, 3, "1.1.0", "The new version didn't get ready.", null);

        // No way from the version before, so neither from an older one.
        await NewVersionAsync(author, templateId, "1.3.0", null);
        Assert.Contains("gave no way", (await OfferAsync(api, second)).GetProperty("refusal").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await UpgradeAsync(api, second, 4)).StatusCode);
        Assert.Empty((await owner.NoticesAboutAsync("Version 1.3.0")));

        // One that works from any older version leads past the broken one and the gap.
        await NewVersionAsync(author, templateId, "1.4.0", "echo from anywhere", command: "true", fromAny: true);
        Assert.Equal(["1.4.0"], (await OfferAsync(api, first)).GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()));
        await Tenant.ReadAsync(await UpgradeAsync(api, first, 5), "upgrade");
        Assert.Equal("1.4.0", (await EndAsync(owner, first)).GetProperty("templateVersion").GetString());

        foreach (var vmId in new[] { first, second })
            await Tenant.ReadAsync(await api.DeleteAsync($"/api/vms/{vmId}?snapshots=true"), "delete the VM");

        async Task FailsAsync(string vmId, int number, string staysOn, string reason, string? output)
        {
            await Tenant.ReadAsync(await UpgradeAsync(api, vmId, number), "upgrade");
            var vm = await EndAsync(owner, vmId);
            Assert.Equal(staysOn, vm.GetProperty("templateVersion").GetString());
            var failure = vm.GetProperty("upgradeFailure");
            Assert.Equal(reason, failure.GetProperty("reason").GetString());
            if (output != null) Assert.Equal(output, failure.GetProperty("output").GetString());
            Assert.Contains(vm.GetProperty("messages").EnumerateArray(), m =>
                m.GetProperty("text").GetString()!.EndsWith($"The VM has its old disk back and runs version {staysOn}.", StringComparison.Ordinal));
            Assert.False(vm.TryGetProperty("move", out _));
            // It works as before, and can be tried again.
            await Stack.Eventually("the old service to be ready again", Patience, async () =>
                !(await OfferAsync(api, vmId)).TryGetProperty("refusal", out _));
        }
    }

    [Fact]
    public async Task Nothing_happens_to_a_vm_in_which_nothing_has_to_change()
    {
        var (author, templateId) = await PublishAsync(price: 0m);
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        using var api = owner.Api();
        var vmId = await DeployAsync(owner, templateId);
        await NewVersionAsync(author, templateId, "1.1.0", "");
        Assert.False((await OfferAsync(api, vmId)).GetProperty("needsRestart").GetBoolean());

        await Tenant.ReadAsync(await UpgradeAsync(api, vmId, 2), "upgrade");
        var vm = (await owner.GetVmAsync(vmId)).GetProperty("vm");
        Assert.Equal("1.1.0", vm.GetProperty("templateVersion").GetString());
        Assert.False(vm.TryGetProperty("upgrade", out _));
        Assert.Empty(await SnapshotsAsync(api, vmId));
        await owner.DeleteVmAsync(vmId);
    }

    private async Task<(Tenant Author, string TemplateId)> PublishAsync(decimal price)
    {
        var author = new Tenant(stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        return (author, await author.PublishTemplateAsync(price, OldPort));
    }

    /// <summary>Published and seen by the server's loop, so that owners were told.</summary>
    private async Task NewVersionAsync(
        Tenant author, string templateId, string version, string? script, int? port = null, string? command = null, decimal? price = null,
        bool fromAny = false)
    {
        using var api = author.Api();
        var revised = await Tenant.ReadAsync(await api.PostAsync($"/api/marketplace/templates/{templateId}/revise", null), "revise");
        var draft = JsonNode.Parse(revised.GetProperty("data").GetRawText())!;
        Assert.Null((string?)draft["upgradeScript"]); // the one before led to the version before
        var id = (string)draft["id"]!;
        draft["version"] = version;
        draft["upgradeScript"] = script;
        draft["upgradesFromAnyVersion"] = fromAny;
        if (price != null) draft["templatePrice"] = price;
        if (port != null) draft["exposedPorts"]![0]!["port"] = port;
        if (command != null)
            draft["exposedPorts"]![0]!["readinessCheck"] = JsonSerializer.SerializeToNode(new { strategy = 2, execCommand = command, timeoutSeconds = 30 });
        await Tenant.ReadAsync(await api.PutAsJsonAsync($"/api/marketplace/templates/{id}", draft), "save the draft");
        await Tenant.ReadAsync(await api.PatchAsync($"/api/marketplace/templates/{id}/publish", null), "submit the new version");
        await Tenant.ApproveTemplateAsync(stack, id);
        await Task.Delay(TimeSpan.FromSeconds(4)); // two rounds of Upgrade__NewsInterval
    }

    private static async Task<string> DeployAsync(Tenant tenant, string templateId)
    {
        using var api = tenant.Api();
        var vmId = (await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-upgrade" }), "deploy"))
            .GetProperty("data").GetProperty("vmId").GetString()!;
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, Patience);
        await Stack.Eventually("the VM's services to be ready", Patience, async () =>
            (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("services").EnumerateArray()
                .All(s => s.GetProperty("status").GetString() == "Ready"));
        return vmId;
    }

    private static async Task<JsonElement> EndAsync(Tenant owner, string vmId)
    {
        JsonElement vm = default;
        await Stack.Eventually("the upgrade to end", Patience, async () =>
            !(vm = (await owner.GetVmAsync(vmId)).GetProperty("vm")).TryGetProperty("upgrade", out _));
        return vm;
    }

    private static async Task<JsonElement> OfferAsync(HttpClient api, string vmId) => (await OfferOrNoneAsync(api, vmId))!.Value;

    private static async Task<JsonElement?> OfferOrNoneAsync(HttpClient api, string vmId) =>
        (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}/upgrade"), "offer")).TryGetProperty("data", out var offer) ? offer : null;

    private static Task<HttpResponseMessage> UpgradeAsync(HttpClient api, string vmId, int toNumber) =>
        api.PostAsJsonAsync($"/api/vms/{vmId}/upgrade", new { toNumber });

    private static async Task<List<JsonElement>> SnapshotsAsync(HttpClient api, string vmId) =>
        (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}/snapshots"), "snapshots")).GetProperty("data").GetProperty("snapshots")
            .EnumerateArray().ToList();

    private static List<int> PortsOf(JsonElement vm) =>
        vm.TryGetProperty("directAccess", out var access) && access.ValueKind == JsonValueKind.Object
            ? access.GetProperty("portMappings").EnumerateArray().Select(p => p.GetProperty("vmPort").GetInt32()).ToList() : [];
}
