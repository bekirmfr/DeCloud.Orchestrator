using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>Credits for a post, for content and for friends. dev/compose.yml has the amounts.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class EarnTests(Stack stack)
{
    [Fact]
    public async Task An_administrator_approves_a_post_once_and_can_refuse_content()
    {
        var customer = await SignedInAsync();
        var post = $"https://x.com/Somebody/status/{Random.Shared.NextInt64(1, long.MaxValue)}";
        Assert.Equal("Connect a Google or GitHub account first.", await SendAsync(customer, "Share", post));
        Assert.False((await EarnAsync(customer)).TryGetProperty("code", out _));
        await WelcomeAsync(customer);

        foreach (var wrong in new[] { "https://x.com/somebody", "https://x.com.evil.example/a/status/1", "http://x.com/a/status/1", "javascript:alert(1)", "https://x.com@evil.example/a/status/1" })
            Assert.Contains("not the address of a post", await SendAsync(customer, "Share", wrong));
        Assert.Contains("not a web address", await SendAsync(customer, "Content", "javascript:alert(1)"));

        Assert.Null(await SendAsync(customer, "Share", post + "?s=20"));
        Assert.Equal("You already sent one in.", await SendAsync(customer, "Share", post + "1"));
        // Nor can somebody else send in the same post, however its address is written.
        var other = await SignedInAsync();
        await WelcomeAsync(other);
        Assert.Equal("This was already sent in.", await SendAsync(other, "Share", post.Replace("x.com/Somebody", "twitter.com/somebody")));

        // Only an administrator decides.
        var id = $"share:{customer.Address}";
        using (var api = customer.Api())
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await api.GetAsync("/api/admin/rewards")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await api.PostAsync($"/api/admin/rewards/{id}/approve", null)).StatusCode);
        }
        using var admin = await AdminAsync();
        var waiting = (await Tenant.ReadAsync(await admin.GetAsync("/api/admin/rewards"), "claims")).GetProperty("data")
            .EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);
        Assert.Equal((await EarnAsync(customer)).GetProperty("code").GetString(), waiting.GetProperty("code").GetString());

        var decisions = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => admin.PostAsync($"/api/admin/rewards/{id}/approve", null)));
        Assert.Single(decisions, d => d.IsSuccessStatusCode);
        Assert.Equal(12m, (await EarnAsync(customer)).GetProperty("earned").GetDecimal()); // 5 + 7
        Assert.Equal("You already sent one in.", await SendAsync(customer, "Share", post + "2"));

        // A refused one brings nothing, says why, and can be replaced.
        var mine = $"https://example.com/{Guid.NewGuid()}";
        Assert.Null(await SendAsync(customer, "Content", mine));
        id = $"content:{customer.Address}";
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/admin/rewards/{id}/refuse", new { reason = " " })).StatusCode);
        await Tenant.ReadAsync(await admin.PostAsJsonAsync($"/api/admin/rewards/{id}/refuse", new { reason = "It is empty." }), "refuse");
        var state = await EarnAsync(customer);
        Assert.Equal(12m, state.GetProperty("earned").GetDecimal());
        Assert.Contains("It is empty.", state.GetProperty("claims").EnumerateArray().Select(c => c.TryGetProperty("reason", out var r) ? r.GetString() : null));
        Assert.Single(await customer.NoticesAboutAsync("It is empty."));
        Assert.Null(await SendAsync(customer, "Content", mine));
    }

    [Fact]
    public async Task A_friend_counts_once_connected_and_with_a_first_vm()
    {
        var inviter = await SignedInAsync();
        await WelcomeAsync(inviter);
        var code = (await EarnAsync(inviter)).GetProperty("code").GetString()!;
        using (var visitor = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = stack.OrchestratorUrl })
        {
            Assert.Equal($"/app/?invite={code}", (await visitor.GetAsync($"/i/{code}")).Headers.Location!.OriginalString);
            Assert.NotEqual(HttpStatusCode.Redirect, (await visitor.GetAsync("/i/%2F%2Fevil.example")).StatusCode);
        }
        Assert.False(await InvitedAsync(inviter, code)); // not oneself

        // Three friends; the stack counts two for each customer.
        var friends = new List<Tenant>();
        for (var i = 0; i < 3; i++)
        {
            var friend = await SignedInAsync();
            Assert.False(await InvitedAsync(friend, "aaaaaaaaaa"));
            Assert.True(await InvitedAsync(friend, code));
            Assert.False(await InvitedAsync(friend, code));
            await SimNodes.AddChargeAsync(friend.Address);
            friends.Add(friend);
        }
        await WelcomeAsync(friends[0]);
        await Stack.Eventually("both to get their credits", TimeSpan.FromSeconds(20), async () =>
            await EarnedAsync(friends[0]) == 10m && await EarnedAsync(inviter) == 10m);
        Assert.Equal(0m, await EarnedAsync(friends[1])); // a VM, but no account

        await WelcomeAsync(friends[1]);
        await WelcomeAsync(friends[2]);
        await Stack.Eventually("all friends to get theirs", TimeSpan.FromSeconds(20), async () =>
            await EarnedAsync(friends[1]) == 10m && await EarnedAsync(friends[2]) == 10m);
        Assert.Equal(15m, await EarnedAsync(inviter)); // 5 + two friends

        // Whoever ran a VM before is no new customer.
        var old = await SignedInAsync();
        await SimNodes.AddChargeAsync(old.Address);
        Assert.False(await InvitedAsync(old, code));
    }

    private async Task<Tenant> SignedInAsync()
    {
        var tenant = new Tenant(stack);
        await tenant.SignInAsync();
        return tenant;
    }

    private async Task WelcomeAsync(Tenant tenant) => await new ConnectedAccountTests(stack).ConnectNewAccountAsync(tenant);

    private async Task<HttpClient> AdminAsync()
    {
        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        return admin.Api();
    }

    private static async Task<JsonElement> EarnAsync(Tenant tenant)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(await api.GetAsync("/api/earn"), "earn")).GetProperty("data");
    }

    private static async Task<decimal> EarnedAsync(Tenant tenant) => (await EarnAsync(tenant)).GetProperty("earned").GetDecimal();

    private static async Task<bool> InvitedAsync(Tenant tenant, string code)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/earn/invited", new { code }), "invited")).GetProperty("data").GetBoolean();
    }

    /// <summary>Returns why it was not taken, or null.</summary>
    private static async Task<string?> SendAsync(Tenant tenant, string kind, string url)
    {
        using var api = tenant.Api();
        var answer = await api.PostAsJsonAsync($"/api/earn/claims/{kind}", new { url });
        return answer.IsSuccessStatusCode ? null
            : (await answer.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("message").GetString();
    }
}
