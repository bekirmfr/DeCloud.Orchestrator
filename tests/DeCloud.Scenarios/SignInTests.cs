using System.Net;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Wallet sign-in (EIP-4361) is accepted only for a message written for this
/// service, this chain and this moment. Each case signs a valid message with one
/// field changed, the way a phishing site or a replayed message would.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class SignInTests
{
    private readonly Stack _stack;
    public SignInTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_message_signed_for_this_service_is_accepted()
    {
        var response = await new Tenant(_stack).TrySignInAsync();
        await Tenant.ReadAsync(response, "sign-in");
    }

    [Fact]
    public Task A_message_signed_for_another_site_is_refused() =>
        AssertRefused(t => t.TrySignInAsync(domain: "evil.example"));

    [Fact]
    public Task A_message_whose_URI_is_another_site_is_refused() =>
        AssertRefused(t => t.TrySignInAsync(uri: "https://evil.example"));

    [Fact]
    public Task A_message_for_another_chain_is_refused() =>
        AssertRefused(t => t.TrySignInAsync(chainId: 1));

    [Fact]
    public Task A_stale_message_is_refused() =>
        AssertRefused(t => t.TrySignInAsync(issuedAt: DateTime.UtcNow.AddHours(-1)));

    private async Task AssertRefused(Func<Tenant, Task<HttpResponseMessage>> signIn)
    {
        var response = await signIn(new Tenant(_stack));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
