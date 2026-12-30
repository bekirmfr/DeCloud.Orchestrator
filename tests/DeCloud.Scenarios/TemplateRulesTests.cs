using System.Net;
using System.Net.Http.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>Rules a template and its one-time fee must follow, asked of the API directly.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class TemplateRulesTests
{
    private readonly Stack _stack;
    public TemplateRulesTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_recommended_tier_worse_than_the_minimum_is_refused()
    {
        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();

        using var refused = await CreateTemplateAsync(author, recommended: QualityTier.Balanced, minimum: QualityTier.Standard);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("quality tier", await refused.Content.ReadAsStringAsync());

        await Tenant.ReadAsync(
            await CreateTemplateAsync(author, recommended: QualityTier.Guaranteed, minimum: QualityTier.Standard),
            "create a template that recommends better than its minimum");
    }

    [Fact]
    public async Task Authors_are_not_refused_over_the_fee_of_their_own_template()
    {
        // Enough credit to run a VM, far too little for the fee.
        var author = await Tenant.ReadyWithCreditsAsync(_stack, 5m);
        var created = await Tenant.ReadAsync(
            await CreateTemplateAsync(author, QualityTier.Standard, QualityTier.Standard, price: 500m), "create template");
        var templateId = created.GetProperty("data").GetProperty("template").GetProperty("id").GetString()!;

        using var api = author.Api();
        var deployed = await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-own" }),
            "deploy own paid template");
        await author.DeleteVmAsync(deployed.GetProperty("data").GetProperty("vmId").GetString()!);
    }

    [Fact]
    public async Task What_the_author_asks_for_holds_whichever_way_a_vm_is_created_or_changed()
    {
        var author = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = author.Api();
        object fixedRule = new { target = "node.locality.country", @operator = "not_in", value = new[] { "KP" } };
        var created = await Tenant.ReadAsync(
            await CreateTemplateAsync(author, QualityTier.Standard, QualityTier.Standard, constraints: [fixedRule]), "create template");
        var templateId = created.GetProperty("data").GetProperty("template").GetProperty("id").GetString()!;

        Task<HttpResponseMessage> CreateVmAsync(int memoryMb, QualityTier tier) => api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-floor", templateId,
            spec = new { virtualCpuCores = 1, memoryBytes = (long)memoryMb << 20, diskBytes = 10L << 30, qualityTier = (int)tier },
        });
        foreach (var tooLittle in new[] { await CreateVmAsync(512, QualityTier.Standard), await CreateVmAsync(1024, QualityTier.Burstable) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, tooLittle.StatusCode);
            Assert.Contains("BELOW_TEMPLATE_MINIMUM", await tooLittle.Content.ReadAsStringAsync());
        }

        var vmId = (await Tenant.ReadAsync(await CreateVmAsync(1024, QualityTier.Standard), "create VM"))
            .GetProperty("data").GetProperty("vmId").GetString()!;
        var vm = await author.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        Assert.Single(vm.GetProperty("spec").GetProperty("constraints").EnumerateArray());

        // Taking the rule away changes nothing, and neither does asking for less.
        var nodeId = vm.GetProperty("nodeId").GetString();
        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/migration", new { nodeId, constraints = Array.Empty<object>() }), "change rules");
        vm = (await author.GetVmAsync(vmId)).GetProperty("vm");
        Assert.Single(vm.GetProperty("spec").GetProperty("constraints").EnumerateArray());
        var smaller = await api.PostAsJsonAsync($"/api/vms/{vmId}/migration",
            new { nodeId, size = new { virtualCpuCores = 1, memoryBytes = 512L << 20, diskBytes = 10L << 30 } });
        Assert.Contains("This template needs at least 1 GB of memory", await smaller.Content.ReadAsStringAsync());
        await author.DeleteVmAsync(vmId);
    }

    /// <summary>The amount is what the card is paid by and what its node keeps free.</summary>
    [Fact]
    public async Task A_shared_graphics_card_needs_an_amount_of_memory()
    {
        var customer = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = customer.Api();
        foreach (var vram in new long?[] { null, 0, (1L << 30) - 1 })
        {
            using var refused = await CreateAsync(vram);
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("GPU_MEMORY_REQUIRED", await refused.Content.ReadAsStringAsync());
        }

        // With an amount it is a matter of nodes. Those that run VMs in this stack have no card.
        using var noNode = await CreateAsync(1L << 30);
        var answer = await noNode.Content.ReadAsStringAsync();
        Assert.DoesNotContain("GPU_MEMORY_REQUIRED", answer);
        Assert.False(noNode.IsSuccessStatusCode, answer);

        // The count of nodes knows about the card too.
        async Task<int> EligibleAsync(int gpuMode) => (await Tenant.ReadAsync(await api.PostAsJsonAsync(
            "/api/vms/scheduling/preview", new { qualityTier = "1", gpuMode, gpuVramBytes = 1L << 30 }), "preview"))
            .GetProperty("data").GetProperty("eligible").GetInt32();
        Assert.True(await EligibleAsync(0) > 0);
        Assert.Equal(0, await EligibleAsync(2));

        Task<HttpResponseMessage> CreateAsync(long? gpuVramBytes) => api.PostAsJsonAsync("/api/vms", new
        {
            name = "scenario-gpu",
            spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, qualityTier = 1, gpuMode = 2, gpuVramBytes },
        });
    }

    private static async Task<HttpResponseMessage> CreateTemplateAsync(
        Tenant author, QualityTier recommended, QualityTier minimum, decimal price = 0m, object[]? constraints = null)
    {
        using var api = author.Api();
        return await api.PostAsJsonAsync("/api/marketplace/templates/create", new
        {
            name = "Scenario template rules",
            slug = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            description = "Test template for the rules",
            category = "dev-tools",
            minimumSpec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, qualityTier = (int)minimum, constraints },
            recommendedSpec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, qualityTier = (int)recommended },
            roleCloudInit = "#cloud-config\nruncmd:\n  - echo hello\n",
            pricingModel = price > 0 ? 1 : 0, // PerDeploy : Free
            templatePrice = price,
            authorRevenueWallet = author.Address,
        });
    }
}
