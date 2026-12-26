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

    private static async Task<HttpResponseMessage> CreateTemplateAsync(
        Tenant author, QualityTier recommended, QualityTier minimum, decimal price = 0m)
    {
        using var api = author.Api();
        object Spec(QualityTier tier) =>
            new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, qualityTier = (int)tier };
        return await api.PostAsJsonAsync("/api/marketplace/templates/create", new
        {
            name = "Scenario template rules",
            slug = "scenario-" + Guid.NewGuid().ToString("N")[..8],
            description = "Test template for the rules",
            category = "dev-tools",
            minimumSpec = Spec(minimum),
            recommendedSpec = Spec(recommended),
            roleCloudInit = "#cloud-config\nruncmd:\n  - echo hello\n",
            pricingModel = price > 0 ? 1 : 0, // PerDeploy : Free
            templatePrice = price,
            authorRevenueWallet = author.Address,
        });
    }
}
