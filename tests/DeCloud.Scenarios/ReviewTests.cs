using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Bad templates show in their ratings, so whoever deployed one can rate it, whatever became
/// of the VM. Its author can't.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class ReviewTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public ReviewTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Customers_can_rate_a_template_after_it_failed_or_was_deleted_and_change_their_mind()
    {
        var templateId = await (await AuthorAsync()).PublishTemplateAsync(price: 0m);

        // Never deployed it: no review, and the page says why.
        var customer = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        Assert.Equal(HttpStatusCode.Forbidden, await RateAsync(customer, templateId, 1));
        Assert.Contains("once you have deployed", Refusal(await MineAsync(customer, templateId)));

        // The deployment fails: a node has 120 GB.
        var failedId = await DeployAsync(customer, templateId, diskGb: 125);
        await Stack.Eventually("the deployment to fail", VmTimeout, async () =>
            (await customer.GetVmAsync(failedId)).GetProperty("vm").GetProperty("status").GetInt32() == (int)VmStatus.Error);
        Assert.Null(Refusal(await MineAsync(customer, templateId)));
        Assert.Equal(HttpStatusCode.OK, await RateAsync(customer, templateId, 1));
        await customer.DeleteVmAsync(failedId);

        // Another one's VM ran and is gone.
        var other = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await DeployAsync(other, templateId, diskGb: 10);
        await other.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await other.DeleteVmAsync(vmId);
        Assert.Equal(HttpStatusCode.OK, await RateAsync(other, templateId, 5));
        Assert.Equal((3d, 2), await RatingAsync(templateId));

        // The first one's new review takes the place of the old one.
        Assert.Equal(HttpStatusCode.OK, await RateAsync(customer, templateId, 4));
        Assert.Equal((4.5, 2), await RatingAsync(templateId));
        Assert.Equal(4, (await MineAsync(customer, templateId)).GetProperty("review").GetProperty("rating").GetInt32());
    }

    [Fact]
    public async Task Authors_cannot_rate_their_own_template()
    {
        var author = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var templateId = await author.PublishTemplateAsync(price: 0m);
        var vmId = await DeployAsync(author, templateId, diskGb: 10);

        Assert.Equal(HttpStatusCode.Forbidden, await RateAsync(author, templateId, 5));
        Assert.Contains("your own template", Refusal(await MineAsync(author, templateId)));
        Assert.Equal((0d, 0), await RatingAsync(templateId));
        await author.DeleteVmAsync(vmId);
    }

    private async Task<Tenant> AuthorAsync()
    {
        var author = new Tenant(_stack);
        await author.SignInAsync();
        await author.AcceptTosAsync();
        return author;
    }

    private static async Task<string> DeployAsync(Tenant tenant, string templateId, long diskGb)
    {
        using var api = tenant.Api();
        var customSpec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = diskGb << 30, qualityTier = (int)QualityTier.Standard };
        return (await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/marketplace/templates/{templateId}/deploy", new { vmName = "scenario-review", customSpec }), "deploy"))
            .GetProperty("data").GetProperty("vmId").GetString()!;
    }

    private static async Task<HttpStatusCode> RateAsync(Tenant tenant, string templateId, int rating)
    {
        using var api = tenant.Api();
        return (await api.PostAsJsonAsync("/api/marketplace/reviews",
            new { resourceType = "template", resourceId = templateId, rating })).StatusCode;
    }

    private static async Task<JsonElement> MineAsync(Tenant tenant, string templateId)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(await api.GetAsync($"/api/marketplace/reviews/template/{templateId}/my"), "own review"))
            .GetProperty("data");
    }

    private static string? Refusal(JsonElement mine) =>
        mine.TryGetProperty("refusal", out var why) ? why.GetString() : null;

    private async Task<(double Average, int Count)> RatingAsync(string templateId)
    {
        using var http = _stack.NewClient();
        var template = (await Tenant.ReadAsync(await http.GetAsync($"/api/marketplace/templates/{templateId}"), "template")).GetProperty("data");
        return (template.GetProperty("averageRating").GetDouble(), template.GetProperty("totalReviews").GetInt32());
    }
}
