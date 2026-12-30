using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Web;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Connecting a Google or GitHub account to a wallet, and the credits for it. The stand-in
/// provider is dev/accounts.py; the test plays the visitor who agrees on its page.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class ConnectedAccountTests(Stack stack)
{
    private const string Path = "/api/user/me/connected-account";
    private const decimal Reward = 5m; // EarnedCredits:Connect

    [Theory]
    [InlineData("google")]
    [InlineData("github")]
    public async Task Connecting_gives_credits_once_and_disconnecting_forgets_the_address(string provider)
    {
        var customer = await SignedInAsync();
        var before = await StateAsync(customer);
        Assert.Equal(["google", "github"], before.GetProperty("providers").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(Reward, before.GetProperty("credits").GetDecimal());

        var me = Account.New();
        Assert.Equal("connectedwithcredits", await ConnectAsync(customer, provider, me));
        Assert.Equal([Reward], await EarnedAsync(customer));
        var state = await StateAsync(customer);
        Assert.Equal((provider, me.Email), (state.GetProperty("provider").GetString(), state.GetProperty("email").GetString()));
        Assert.False(state.TryGetProperty("credits", out _));
        Assert.Contains("5 credits added", Assert.Single((await customer.GetNoticesAsync()).Items).GetProperty("text").GetString());

        // Not a second time: with the same account, with another one, or by asking for it.
        await DisconnectAsync(customer);
        Assert.False((await StateAsync(customer)).TryGetProperty("email", out _));
        Assert.Equal("connected", await ConnectAsync(customer, provider, me));
        Assert.Equal("connected", await ConnectAsync(customer, provider, Account.New()));
        Assert.Equal("You already got these credits.", await CollectAsync(customer));
        Assert.Equal([Reward], await EarnedAsync(customer));
    }

    [Fact]
    public async Task One_account_or_address_gives_credits_to_one_wallet_only()
    {
        var first = await SignedInAsync();
        var second = await SignedInAsync();
        var me = Account.New();
        Assert.Equal("connectedwithcredits", await ConnectAsync(first, "google", me));

        // The same account can't be at two wallets, and after disconnecting it brings nothing more.
        Assert.Equal("inuse", await ConnectAsync(second, "google", me));
        await DisconnectAsync(first);
        Assert.Equal("connected", await ConnectAsync(second, "google", me));
        Assert.Contains("already used", await CollectAsync(second));

        // Nor does the same mailbox at the other provider, however it is written.
        var (name, domain) = (me.Email.Split('@')[0], me.Email.Split('@')[1]);
        Assert.Equal("connected", await ConnectAsync(second, "github", Account.New() with { Email = $"{name.ToUpperInvariant()}+2@{domain}" }));
        Assert.Contains("already used", await CollectAsync(second));
        Assert.Empty(await EarnedAsync(second));
    }

    [Fact]
    public async Task New_github_accounts_and_unconfirmed_addresses_get_nothing()
    {
        var customer = await SignedInAsync();
        Assert.Equal("unconfirmed", await ConnectAsync(customer, "google", Account.New() with { Verified = false }));
        Assert.Equal("unconfirmed", await ConnectAsync(customer, "github", Account.New() with { Verified = false }));
        Assert.False((await StateAsync(customer)).TryGetProperty("email", out _));

        Assert.Equal("connected", await ConnectAsync(customer, "github", Account.New() with { CreatedAt = DateTime.UtcNow.AddDays(-29) }));
        Assert.Contains("account is new", await CollectAsync(customer));
        Assert.Empty(await EarnedAsync(customer));
    }

    [Fact]
    public async Task The_way_back_works_only_in_the_browser_that_began_and_only_for_the_provider_it_began_at()
    {
        var attacker = await SignedInAsync();
        using var attackersBrowser = Browser();
        var victim = Account.New();

        // Somebody else follows the attacker's link and agrees: their account must not end up at the attacker's wallet.
        var page = await BeginAsync(attackersBrowser, attacker, "google");
        using var victimsBrowser = Browser();
        Assert.Equal("failed", await ReturnAsync(victimsBrowser, "google", page, victim));
        // An answer of the other provider doesn't count.
        Assert.Equal("failed", await ReturnAsync(attackersBrowser, "github", page, victim));
        // A changed state doesn't either.
        page = await BeginAsync(attackersBrowser, attacker, "google");
        page["state"] = page["state"]![..^4] + "AAAA";
        Assert.Equal("failed", await ReturnAsync(attackersBrowser, "google", page, victim));
        // A code that was made for another visit fails at the provider (PKCE).
        page = await BeginAsync(attackersBrowser, attacker, "google");
        page["code_challenge"] = "somebody-elses";
        Assert.Equal("failed", await ReturnAsync(attackersBrowser, "google", page, victim));

        Assert.False((await StateAsync(attacker)).TryGetProperty("email", out _));

        using var nobody = stack.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.PostAsync($"{Path}/google", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.GetAsync(Path)).StatusCode);
        using var api = attacker.Api();
        Assert.Equal(HttpStatusCode.NotFound, (await api.PostAsync($"{Path}/Bearer", null)).StatusCode);
    }

    private sealed record Account(string Id, string Email, bool Verified, DateTime CreatedAt)
    {
        public static Account New()
        {
            var n = Random.Shared.NextInt64(1_000_000_000, 1_000_000_000_000);
            return new Account(n.ToString(), $"customer{n}@example.com", true, DateTime.UtcNow.AddYears(-2));
        }

        public object Google => new { sub = Id, email = Email, email_verified = Verified };
        public object GitHub => new { id = long.Parse(Id), email = "shown-in-the-profile@example.com", created_at = CreatedAt.ToString("yyyy-MM-ddTHH:mm:ssZ") };
        public object GitHubEmails => new[]
        {
            new { email = "old@example.com", primary = false, verified = true },
            new { email = Email, primary = true, verified = Verified }
        };
    }

    internal async Task ConnectNewAccountAsync(Tenant tenant) =>
        Assert.Equal("connectedwithcredits", await ConnectAsync(tenant, "google", Account.New()));

    private async Task<Tenant> SignedInAsync()
    {
        var tenant = new Tenant(stack);
        await tenant.SignInAsync();
        return tenant;
    }

    private HttpClient Browser() => new(new CookieJar()) { BaseAddress = stack.OrchestratorUrl, Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// Sends cookies back also over http://127.0.0.1, as browsers do. .NET's own jar keeps the ones
    /// marked Secure for https.
    /// </summary>
    private sealed class CookieJar() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        private readonly Dictionary<string, string> _cookies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (_cookies.Count > 0) request.Headers.Add("Cookie", string.Join("; ", _cookies.Select(c => $"{c.Key}={c.Value}")));
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var cookie in set)
                {
                    Assert.Contains("httponly", cookie);
                    Assert.Contains("secure", cookie);
                    var pair = cookie.Split(';')[0].Split('=', 2);
                    _cookies[pair[0]] = pair[1];
                }
            return response;
        }
    }

    private async Task<string> ConnectAsync(Tenant tenant, string provider, Account account)
    {
        using var browser = Browser();
        return await ReturnAsync(browser, provider, await BeginAsync(browser, tenant, provider), account);
    }

    /// <summary>What our page asks for, and what the provider's page gets from it.</summary>
    private static async Task<System.Collections.Specialized.NameValueCollection> BeginAsync(HttpClient browser, Tenant tenant, string provider)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{Path}/{provider}");
        request.Headers.Authorization = new("Bearer", tenant.AccessToken);
        var url = (await Tenant.ReadAsync(await browser.SendAsync(request), "connect")).GetProperty("data").GetProperty("url").GetString()!;
        Assert.StartsWith("http://accounts.invalid/authorize?", url);
        var query = HttpUtility.ParseQueryString(new Uri(url).Query);
        Assert.Equal($"/api/connect/{provider}/callback", new Uri(query["redirect_uri"]!).AbsolutePath);
        return query;
    }

    /// <summary>The visitor agreed. Returns the word that our profile page gets.</summary>
    private static async Task<string> ReturnAsync(
        HttpClient browser, string provider, System.Collections.Specialized.NameValueCollection page, Account account)
    {
        var code = JsonSerializer.SerializeToUtf8Bytes(new
        {
            challenge = page["code_challenge"],
            user = provider == "google" ? account.Google : account.GitHub,
            emails = account.GitHubEmails
        });
        var response = await browser.GetAsync(
            $"/api/connect/{provider}/callback?state={Uri.EscapeDataString(page["state"]!)}" +
            $"&code={Convert.ToBase64String(code).TrimEnd('=').Replace('+', '-').Replace('/', '_')}");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.OriginalString;
        Assert.StartsWith("/app/profile?connect=", location);
        return location.Split('=')[1];
    }

    private static async Task<JsonElement> StateAsync(Tenant tenant)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(await api.GetAsync(Path), "connected account")).GetProperty("data");
    }

    private static async Task DisconnectAsync(Tenant tenant)
    {
        using var api = tenant.Api();
        await Tenant.ReadAsync(await api.DeleteAsync(Path), "disconnect");
    }

    private static async Task<string> CollectAsync(Tenant tenant)
    {
        using var api = tenant.Api();
        var response = await api.PostAsync($"{Path}/credits", null);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("message").GetString()!;
    }

    private static async Task<List<decimal>> EarnedAsync(Tenant tenant)
    {
        using var api = tenant.Api();
        return (await Tenant.ReadAsync(await api.GetAsync("/api/payment/purchases"), "credits")).GetProperty("data")
            .EnumerateArray().Select(row => row.GetProperty("credits").GetDecimal()).ToList();
    }
}
