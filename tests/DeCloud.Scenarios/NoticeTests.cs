using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The bell itself: who gets a notice, that open pages hear of it, and reading it. What leads
/// to a notice is tested where it happens (billing, moves, lost nodes, suspension, settlement).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class NoticeTests(Stack stack)
{
    [Fact]
    public async Task A_notice_reaches_only_its_wallet_and_stays_unread_until_it_was_seen()
    {
        var customer = await Tenant.ReadyWithCreditsAsync(stack, 1m);
        var stranger = await Tenant.ReadyWithCreditsAsync(stack, 1m);
        Assert.Empty((await customer.GetNoticesAsync()).Items);

        var told = 0;
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(stack.OrchestratorUrl, "/hub/orchestrator"),
                options => options.AccessTokenProvider = () => Task.FromResult(customer.AccessToken))
            .Build();
        hub.On("NoticeAdded", () => { Interlocked.Increment(ref told); });
        await hub.StartAsync();
        await hub.InvokeAsync("SubscribeToUser", customer.Address);

        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        using var adminApi = admin.Api();
        async Task AsAdminAsync(string what) => await Tenant.ReadAsync(await adminApi.PostAsJsonAsync(
            $"/api/admin/compliance/{what}", new { wallet = customer.Address, reason = "scenario test" }), what);
        await AsAdminAsync("suspend");
        await Stack.Eventually("the open page to hear of it", TimeSpan.FromSeconds(10), () => Task.FromResult(told == 1));

        var (items, unread) = await customer.GetNoticesAsync();
        Assert.Equal("/profile", Assert.Single(items).GetProperty("link").GetString());
        Assert.Equal(1, unread);
        Assert.Empty((await stranger.GetNoticesAsync()).Items);

        // Read up to the one that was seen. A later one is new again.
        var seen = items[0].GetProperty("createdAt").GetString()!;
        await ReadUpToAsync(customer, seen);
        Assert.Equal(0, (await customer.GetNoticesAsync()).Unread);
        await AsAdminAsync("unsuspend");
        (items, unread) = await customer.GetNoticesAsync();
        Assert.Equal((2, 1), (items.Count, unread));

        // Both also left through the channel that the test stack has.
        await Stack.Eventually("the channel to have them", TimeSpan.FromSeconds(20), async () =>
            (await SimNodes.OrchestratorLogAsync()).Split('\n').Count(l => l.Contains($"Notice for {customer.Address}: ")) == 2);

        // An earlier moment doesn't make read ones new, and a late one doesn't hide what is to come.
        await ReadUpToAsync(customer, "2020-01-01T00:00:00Z");
        Assert.Equal(1, (await customer.GetNoticesAsync()).Unread);
        await ReadUpToAsync(customer, "2100-01-01T00:00:00Z");
        Assert.Equal(0, (await customer.GetNoticesAsync()).Unread);
        await AsAdminAsync("suspend");
        Assert.Equal(1, (await customer.GetNoticesAsync()).Unread);

        using var nobody = stack.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync("/api/user/me/notices")).StatusCode);
    }

    [Fact]
    public async Task Admins_hear_of_abuse_reports_once_a_day_for_each_priority()
    {
        using var anybody = stack.NewClient();
        for (var i = 0; i < 2; i++)
            await Tenant.ReadAsync(await anybody.PostAsJsonAsync("/api/abuse", new
            {
                category = "Dmca", reportedResource = "vm-of-this-test", description = "A report made by a scenario test."
            }), "abuse report");

        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        // Two if midnight (UTC) fell between them, or earlier runs were on another day.
        var days = (await admin.GetNoticesAsync()).Items
            .Where(n => n.GetProperty("text").GetString()!.StartsWith("An abuse report with priority P2", StringComparison.Ordinal))
            .Select(n => n.GetProperty("createdAt").GetDateTime().Date).ToList();
        Assert.NotEmpty(days);
        Assert.Equal(days.Distinct(), days);
    }

    private static async Task ReadUpToAsync(Tenant tenant, string moment)
    {
        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.PutAsJsonAsync("/api/user/me/notices/read", new { upTo = moment }), "read notices");
    }
}
