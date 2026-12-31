using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>A VM keeps the version of the template that it was deployed from.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class TemplateVersionTests
{
    private const int OldPort = 7001, NewPort = 7002;
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public TemplateVersionTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_vm_keeps_the_price_and_ports_of_the_version_it_came_from()
    {
        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        using var authorApi = author.Api();
        var templateId = await author.PublishTemplateAsync(price: 1m, OldPort);

        // A new version, with another price and port. It needs a name of its own.
        var revised = await Tenant.ReadAsync(await authorApi.PostAsync($"/api/marketplace/templates/{templateId}/revise", null), "revise");
        var draft = JsonNode.Parse(revised.GetProperty("data").GetRawText())!;
        var draftId = (string)draft["id"]!;
        draft["templatePrice"] = 3m;
        draft["exposedPorts"]![0]!["port"] = NewPort;
        await SaveAsync(authorApi, draft);
        using var refused = await authorApi.PatchAsync($"/api/marketplace/templates/{draftId}/publish", null);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("already has a version 1.0.0", await refused.Content.ReadAsStringAsync());
        draft["version"] = "1.1.0";
        await SaveAsync(authorApi, draft);
        await Tenant.ReadAsync(await authorApi.PatchAsync($"/api/marketplace/templates/{draftId}/publish", null), "submit the new version");

        // It goes live right after the customer clicked Deploy, before the VM has started.
        var customer = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var oldVm = await DeployAsync(customer, templateId);
        await Tenant.ApproveTemplateAsync(_stack, templateId: draftId);
        Assert.Single(await author.NoticesAboutAsync("Your template Scenario template was approved"));
        Assert.Single(await author.NoticesAboutAsync("The new version of your template Scenario template was approved"));
        var newVm = await DeployAsync(customer, templateId);
        await CheckAsync(customer, oldVm, "1.0.0", 1m, OldPort);
        await CheckAsync(customer, newVm, "1.1.0", 3m, NewPort);

        // An earlier version on request, but only one that exists.
        using var api = customer.Api();
        var spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30 };
        using var unknown = await api.PostAsJsonAsync("/api/vms", new { name = "scenario-version", templateId, templateVersion = 9, spec });
        Assert.Contains("no version 9", await unknown.Content.ReadAsStringAsync());
        var pinned = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms",
            new { name = "scenario-version", templateId, templateVersion = 1, spec }), "deploy version 1")).GetProperty("data").GetProperty("vmId").GetString()!;
        await CheckAsync(customer, pinned, "1.0.0", 1m, OldPort);

        var versions = (await Tenant.ReadAsync(await authorApi.GetAsync($"/api/marketplace/templates/{templateId}/versions"), "versions"))
            .GetProperty("data").EnumerateArray().Select(v => (v.GetProperty("number").GetInt32(), v.GetProperty("version").GetString()));
        Assert.Equal([(2, "1.1.0"), (1, "1.0.0")], versions);

        // Deleted: gone for new VMs, whichever way they are asked for. The old ones stay as they are.
        await Tenant.ReadAsync(await authorApi.DeleteAsync($"/api/marketplace/templates/{templateId}"), "delete template");
        using var byTemplate = await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-gone" });
        Assert.Equal(HttpStatusCode.NotFound, byTemplate.StatusCode);
        using var direct = await api.PostAsJsonAsync("/api/vms", new { name = "scenario-gone", templateId, spec });
        Assert.Contains("Template not found", await direct.Content.ReadAsStringAsync());
        await CheckAsync(customer, oldVm, "1.0.0", 1m, OldPort);

        await customer.DeleteVmAsync(oldVm);
        await customer.DeleteVmAsync(newVm);
        await customer.DeleteVmAsync(pinned);
    }

    [Fact]
    public async Task Admins_hear_of_a_submitted_template_and_its_author_of_the_refusal()
    {
        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        var templateId = await author.PublishTemplateAsync(price: 0m, approve: false);

        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        Assert.NotEmpty(await admin.NoticesAboutAsync("waits for your review"));
        using var adminApi = admin.Api();
        await Tenant.ReadAsync(await adminApi.PostAsJsonAsync(
            $"/api/marketplace/templates/{templateId}/reject", new { reason = "It needs a better description." }), "reject");
        Assert.EndsWith("It needs a better description.", Assert.Single(await author.NoticesAboutAsync("was not approved")));
    }

    [Fact]
    public async Task An_approval_only_counts_for_what_the_admin_has_read()
    {
        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        var templateId = await author.PublishTemplateAsync(price: 0m, approve: false);
        var url = $"/api/marketplace/templates/{templateId}";

        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        using var adminApi = admin.Api();
        var read = await Tenant.ReadAsync(await adminApi.GetAsync(url), "read it");

        // Meanwhile its author changes it and submits it again.
        using var authorApi = author.Api();
        await Tenant.ReadAsync(await authorApi.PostAsync($"{url}/cancel-review", null), "withdraw");
        var draft = JsonNode.Parse(read.GetProperty("data").GetRawText())!;
        draft["description"] = "Something else than the admin read.";
        await SaveAsync(authorApi, draft);
        await Tenant.ReadAsync(await authorApi.PatchAsync($"{url}/publish", null), "submit again");

        using var late = await Tenant.ApproveAsync(adminApi, read);
        Assert.Equal(HttpStatusCode.Conflict, late.StatusCode);
        Assert.Contains("changed after you opened it", await late.Content.ReadAsStringAsync());
        using var blind = await adminApi.PostAsJsonAsync($"{url}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, blind.StatusCode);

        read = await Tenant.ReadAsync(await adminApi.GetAsync(url), "read it again");
        await Tenant.ReadAsync(await Tenant.ApproveAsync(adminApi, read), "approve");
    }

    private static async Task SaveAsync(HttpClient api, JsonNode draft) =>
        await Tenant.ReadAsync(await api.PutAsJsonAsync($"/api/marketplace/templates/{(string)draft["id"]!}", draft), "save the draft");

    private static async Task<string> DeployAsync(Tenant tenant, string templateId)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-version" }), "deploy"))
            .GetProperty("data").GetProperty("vmId").GetString()!;
    }

    private static async Task CheckAsync(Tenant tenant, string vmId, string version, decimal fee, int port)
    {
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Stack.Eventually($"the fee and port of version {version}", VmTimeout, async () =>
        {
            var fees = (await tenant.GetUsageAsync(vmId)).Where(u => u.GetProperty("kind").GetString() == "TemplateFee")
                .Select(u => u.GetProperty("cost").GetDecimal()).ToList();
            var vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            var ports = vm.TryGetProperty("directAccess", out var access) && access.ValueKind == JsonValueKind.Object
                ? access.GetProperty("portMappings").EnumerateArray().Select(p => p.GetProperty("vmPort").GetInt32()).ToList()
                : [];
            if (fees.Count == 0 || ports.Count == 0) return false;
            Assert.Equal([fee], fees);
            Assert.Equal([port], ports);
            Assert.Equal(version, vm.GetProperty("templateVersion").GetString());
            return true;
        });
    }
}
