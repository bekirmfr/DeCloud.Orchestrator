using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>A VM's login goes ahead in a request body, and its ticket opens one connection for its owner.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class VmLoginTests(Stack stack)
{
    [Fact]
    public async Task A_ticket_is_for_the_owner_and_one_connection()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        var login = new { user = "root", password = "p&ip=10.0.0.1" };

        using var nobody = stack.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await nobody.PostAsJsonAsync($"/api/vms/{vmId}/login", login)).StatusCode);
        using var other = (await Tenant.ReadyWithCreditsAsync(stack, 25m)).Api();
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/vms/{vmId}/login", login)).StatusCode);

        using var api = owner.Api();
        var ticket = (await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/login", login), "login"))
            .GetProperty("data").GetProperty("ticket").GetString()!;
        // Neither a wrong ticket nor the old way with the login in the address opens anything.
        Assert.Equal(HttpStatusCode.Unauthorized, await ConnectAsync(api, vmId, $"ticket={new string('0', 32)}"));
        Assert.Equal(HttpStatusCode.Unauthorized, await ConnectAsync(api, vmId, "user=root&password=x"));
        Assert.NotEqual(HttpStatusCode.Unauthorized, await ConnectAsync(api, vmId, $"ticket={ticket}"));
        Assert.Equal(HttpStatusCode.Unauthorized, await ConnectAsync(api, vmId, $"ticket={ticket}"));

        await owner.DeleteVmAsync(vmId);
    }

    private static async Task<HttpStatusCode> ConnectAsync(HttpClient api, string vmId, string query)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        var address = new UriBuilder(new Uri(api.BaseAddress!, $"/api/terminal-proxy/{vmId}?{query}")) { Scheme = "ws" }.Uri;
        try { await socket.ConnectAsync(address, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token); }
        catch (WebSocketException) { }
        return socket.HttpStatusCode;
    }
}
