using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node's country counts only while its internet address is in that country too. These tests
/// call from Germany; dev/countries.csv says which address is where.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class LocationTests
{
    private const string GermanAddress = "10.20.250.1", FrenchAddress = "10.20.250.50", UnknownAddress = "192.0.2.1";

    private readonly Stack _stack;
    public LocationTests(Stack stack) => _stack = stack;

    [Theory]
    [InlineData("DE", null, true)]
    [InlineData("FR", null, false)]
    [InlineData("ZZ", null, false)]
    [InlineData("FR", FrenchAddress, false)] // what a node says about its own address counts for nothing
    [InlineData("DE", FrenchAddress, true)]
    public async Task A_country_is_confirmed_by_the_address_that_the_node_really_calls_from(
        string country, string? claimedAddress, bool confirmed)
    {
        var (nodeId, token) = await new Operator(_stack, country, claimedAddress: claimedAddress).RegisterAsync();
        var at = await LocalityAsync(nodeId, token);
        Assert.Equal("DE", at.GetProperty("ipDerivedCountry").GetString());
        Assert.Equal(confirmed, at.GetProperty("countryConfirmed").GetBoolean());
        await DeregisterAsync(nodeId, token);
    }

    [Fact]
    public async Task Every_heartbeat_checks_the_address_again()
    {
        var (nodeId, token) = await new Operator(_stack, "DE").RegisterAsync();
        async Task<bool> ConfirmedAfterAsync(string forwardedFor)
        {
            await SimNodes.ThroughWebServerAsync(forwardedFor, token, $"/api/nodes/{nodeId}/heartbeat",
                JsonSerializer.Serialize(new { nodeId, metrics = new { }, schedulingConfigVersion = 0 }));
            return (await LocalityAsync(nodeId, token)).GetProperty("countryConfirmed").GetBoolean();
        }

        Assert.False(await ConfirmedAfterAsync(FrenchAddress));
        Assert.True(await ConfirmedAfterAsync(GermanAddress));
        Assert.False(await ConfirmedAfterAsync($"{GermanAddress}, {FrenchAddress}")); // the first one is the node's own word
        Assert.True(await ConfirmedAfterAsync($"{FrenchAddress}, {GermanAddress}"));
        Assert.False(await ConfirmedAfterAsync(UnknownAddress));
        await DeregisterAsync(nodeId, token);
    }

    private async Task<JsonElement> LocalityAsync(string nodeId, string token)
    {
        using var http = _stack.NewClient(token);
        return (await Tenant.ReadAsync(await http.GetAsync($"/api/nodes/{nodeId}"), "node"))
            .GetProperty("data").GetProperty("locality");
    }

    private async Task DeregisterAsync(string nodeId, string token)
    {
        using var api = _stack.NewClient(token);
        await Tenant.ReadAsync(
            await api.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }), "deregister");
    }
}
