using System.Net;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// What the server tells a browser about our own pages. The stack's Caddy serves only the VMs'
/// addresses, so these requests carry the headers that the live Caddy adds.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class SiteProtectionTests
{
    private readonly Stack _stack;
    public SiteProtectionTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_visitor_without_encryption_is_sent_to_https()
    {
        using var response = await GetAsync("/app/vms?a=1&b=%2F", ("X-Forwarded-Proto", "http"));

        Assert.Equal(HttpStatusCode.PermanentRedirect, response.StatusCode);
        Assert.Equal($"https://{_stack.OrchestratorUrl.Host}/app/vms?a=1&b=%2F", response.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task Our_pages_run_only_our_own_scripts_and_stay_on_https()
    {
        using var response = await GetAsync("/", ("X-Forwarded-Proto", "https"));

        var rules = Header(response, "Content-Security-Policy")!.Split("; ");
        Assert.Contains("script-src 'self'", rules);
        Assert.Contains("frame-ancestors 'none'", rules);
        Assert.StartsWith("max-age=", Header(response, "Strict-Transport-Security"));
    }

    [Fact]
    public async Task A_visitor_cannot_pose_as_a_customers_site()
    {
        // The server once passed requests with this header on to a node, with the node's key.
        using var response = await GetAsync("/", ("X-DeCloud-Subdomain", "no-such-vm"), ("X-Forwarded-Proto", "https"));

        Assert.NotNull(Header(response, "Content-Security-Policy")); // treated as any visitor of our own pages
        Assert.NotEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/swagger")]
    [InlineData("/swagger/index.html")]
    [InlineData("/swagger/v1/swagger.json")]
    public async Task The_list_of_endpoints_is_not_public(string path)
    {
        using var response = await GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<HttpResponseMessage> GetAsync(string path, params (string Name, string Value)[] headers)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = _stack.OrchestratorUrl };
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        foreach (var (name, value) in headers)
            request.Headers.Add(name, value);
        return await http.SendAsync(request);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
}
