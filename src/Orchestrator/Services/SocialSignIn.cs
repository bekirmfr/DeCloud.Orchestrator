using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;

namespace Orchestrator.Services;

/// <summary>
/// Asks Google and GitHub who the visitor is, with ASP.NET's own OAuth handler: it makes and checks
/// the state, ties it to the browser with a cookie, and uses PKCE. The answer is handed to
/// <see cref="ConnectedAccounts"/>. It never starts a session, and no token of the provider is kept.
/// Register DeCloud there with https://{domain}/api/connect/{google|github}/callback .
/// </summary>
public static class SocialSignIn
{
    public const string Google = "google", GitHub = "github";

    private const string WalletItem = "wallet", UrlItem = "SocialSignIn.Url";
    private const string Verified = "email_verified", Since = "created_at";

    /// <summary>What this server is registered at. Nothing without the key for fingerprints.</summary>
    public static List<string> Providers(IConfiguration configuration) =>
        string.IsNullOrEmpty(configuration["SocialSignIn:FingerprintKey"]) ? [] :
        new[] { Google, GitHub }.Where(p =>
            !string.IsNullOrEmpty(configuration[$"SocialSignIn:{p}:ClientId"]) &&
            !string.IsNullOrEmpty(configuration[$"SocialSignIn:{p}:ClientSecret"])).ToList();

    public static AuthenticationBuilder AddSocialSignIn(this AuthenticationBuilder authentication, IConfiguration configuration)
    {
        foreach (var provider in Providers(configuration))
            authentication.AddOAuth(provider, options =>
            {
                var section = configuration.GetSection($"SocialSignIn:{provider}");
                options.ClientId = section["ClientId"]!;
                options.ClientSecret = section["ClientSecret"]!;
                options.CallbackPath = $"/api/connect/{provider}/callback";
                options.UsePkce = true;
                options.RemoteAuthenticationTimeout = TimeSpan.FromMinutes(10);
                // The provider sends the visitor back with an ordinary link.
                options.CorrelationCookie.SameSite = SameSiteMode.Lax;
                // Never used, because no session starts here. The handler wants a name.
                options.SignInScheme = "none";

                // The test stack has its own provider.
                if (provider == Google)
                {
                    options.AuthorizationEndpoint = section["AuthorizationEndpoint"] ?? "https://accounts.google.com/o/oauth2/v2/auth";
                    options.TokenEndpoint = section["TokenEndpoint"] ?? "https://oauth2.googleapis.com/token";
                    options.UserInformationEndpoint = section["UserInformationEndpoint"] ?? "https://openidconnect.googleapis.com/v1/userinfo";
                    options.Scope.Add("openid");
                    options.Scope.Add("email");
                }
                else
                {
                    options.AuthorizationEndpoint = section["AuthorizationEndpoint"] ?? "https://github.com/login/oauth/authorize";
                    options.TokenEndpoint = section["TokenEndpoint"] ?? "https://github.com/login/oauth/access_token";
                    options.UserInformationEndpoint = section["UserInformationEndpoint"] ?? "https://api.github.com/user";
                    options.Scope.Add("user:email");
                }

                options.Events = new OAuthEvents
                {
                    // Our page asks for the address and goes there itself. Somebody with several
                    // accounts may choose.
                    OnRedirectToAuthorizationEndpoint = context =>
                    {
                        context.HttpContext.Items[UrlItem] = context.RedirectUri + "&prompt=select_account";
                        return Task.CompletedTask;
                    },
                    OnCreatingTicket = context => provider == Google ? ReadGoogleAsync(context) : ReadGitHubAsync(context),
                    OnTicketReceived = async context =>
                    {
                        var identity = context.Principal!;
                        var outcome = !identity.HasClaim(Verified, "true")
                            ? ConnectOutcome.Unconfirmed
                            : await context.HttpContext.RequestServices.GetRequiredService<ConnectedAccounts>().ConnectAsync(
                                context.Properties!.Items[WalletItem]!, provider,
                                identity.FindFirstValue(ClaimTypes.NameIdentifier)!, identity.FindFirstValue(ClaimTypes.Email)!,
                                identity.FindFirstValue(Since) is { } since ? DateTimeOffset.Parse(since).UtcDateTime : null);
                        BackToProfile(context.Response, outcome.ToString());
                        context.HandleResponse();
                    },
                    OnRemoteFailure = context =>
                    {
                        // Also when the visitor said no. Nothing the visitor's link says goes to the page.
                        context.HttpContext.RequestServices.GetRequiredService<ILogger<ConnectedAccounts>>()
                            .LogInformation("Connecting {Provider} failed: {Reason}", provider, context.Failure?.Message);
                        BackToProfile(context.Response, "Failed");
                        context.HandleResponse();
                        return Task.CompletedTask;
                    }
                };
            });
        return authentication;
    }

    /// <summary>The provider's page for this wallet. The way back works in this browser only.</summary>
    public static async Task<string> BeginAsync(HttpContext context, string provider, string wallet)
    {
        await context.ChallengeAsync(provider, new AuthenticationProperties { Items = { [WalletItem] = wallet } });
        return (string)context.Items[UrlItem]!;
    }

    private static void BackToProfile(HttpResponse response, string outcome) =>
        response.Redirect($"/app/profile?connect={outcome.ToLowerInvariant()}");

    private static async Task ReadGoogleAsync(OAuthCreatingTicketContext context)
    {
        using var user = await GetAsync(context, context.Options.UserInformationEndpoint);
        var email = user.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
        var verified = user.RootElement.TryGetProperty("email_verified", out var v) && v.ValueKind == JsonValueKind.True;
        AddClaims(context, user.RootElement.GetProperty("sub").GetString(), email, verified, null);
    }

    private static async Task ReadGitHubAsync(OAuthCreatingTicketContext context)
    {
        using var user = await GetAsync(context, context.Options.UserInformationEndpoint);
        // The address in the profile can be anything. This list says which one is confirmed.
        using var emails = await GetAsync(context, context.Options.UserInformationEndpoint + "/emails");
        var primary = emails.RootElement.EnumerateArray().FirstOrDefault(e => e.GetProperty("primary").GetBoolean());
        var known = primary.ValueKind == JsonValueKind.Object;
        AddClaims(context, user.RootElement.GetProperty("id").GetInt64().ToString(),
            known ? primary.GetProperty("email").GetString() : null,
            known && primary.GetProperty("verified").GetBoolean(),
            user.RootElement.GetProperty("created_at").GetString());
    }

    private static void AddClaims(OAuthCreatingTicketContext context, string? id, string? email, bool verified, string? since)
    {
        if (string.IsNullOrEmpty(id)) throw new AuthenticationFailureException("The provider named no account.");
        context.Identity!.AddClaim(new Claim(ClaimTypes.NameIdentifier, id));
        context.Identity.AddClaim(new Claim(ClaimTypes.Email, email ?? ""));
        if (verified && !string.IsNullOrEmpty(email)) context.Identity.AddClaim(new Claim(Verified, "true"));
        if (since != null) context.Identity.AddClaim(new Claim(Since, since));
    }

    private static async Task<JsonDocument> GetAsync(OAuthCreatingTicketContext context, string url)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("DeCloud"); // GitHub refuses requests without one
        using var response = await context.Backchannel.SendAsync(request, context.HttpContext.RequestAborted);
        response.EnsureSuccessStatusCode();
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
    }
}
