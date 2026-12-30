using System.Net.Http.Json;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The connections that stay open: live updates (/hub/orchestrator), terminal and files.
/// They skip the ordinary API controllers, so who may use them is checked here.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class LiveAccessTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;

    public LiveAccessTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Live_updates_need_a_login()
    {
        await using var hub = Hub(token: null);
        var refused = await Assert.ThrowsAsync<HttpRequestException>(() => hub.StartAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task Live_updates_reach_only_the_owner_and_accept_no_reports()
    {
        var (owner, vmId, stranger) = await RunningVmAndStrangerAsync();

        // A stranger can follow neither the VM nor its owner, and a VM that
        // isn't theirs looks the same as one that doesn't exist.
        await using var strangerHub = Hub(stranger.AccessToken);
        var strangerSaw = Listen(strangerHub);
        await strangerHub.StartAsync();
        var notYours = await Assert.ThrowsAsync<HubException>(() => strangerHub.InvokeAsync("SubscribeToVm", vmId));
        var notThere = await Assert.ThrowsAsync<HubException>(() => strangerHub.InvokeAsync("SubscribeToVm", "no-such-vm"));
        Assert.Contains("VM not found", notYours.Message);
        Assert.Equal(notThere.Message, notYours.Message);
        await Assert.ThrowsAsync<HubException>(() => strangerHub.InvokeAsync("SubscribeToUser", owner.Address));

        // Nobody, the owner included, can tell the server what a VM is doing.
        await using var ownerHub = Hub(owner.AccessToken);
        var ownerSaw = Listen(ownerHub);
        await ownerHub.StartAsync();
        foreach (var (method, args) in new (string, object?[])[]
                 {
                     ("ReportVmStatus", [vmId, "Stopped", null]),
                     ("ReportVmAccessInfo", [vmId, new { sshHost = "203.0.113.9", sshPort = 22 }]),
                     ("ReportVmMetrics", [vmId, new { }]),
                     ("RegisterAsNode", ["any-node", "any-token"]),
                     ("SubscribeToNode", ["any-node"]),
                 })
        {
            var gone = await Assert.ThrowsAsync<HubException>(() => ownerHub.InvokeCoreAsync(method, args));
            Assert.Contains("Method does not exist", gone.Message);
        }

        // The owner still hears about their VM, on both subscriptions; an admin may follow it too.
        await ownerHub.InvokeAsync("SubscribeToVm", vmId);
        await using var dashboard = Hub(owner.AccessToken);
        var dashboardSaw = Listen(dashboard);
        await dashboard.StartAsync();
        await dashboard.InvokeAsync("SubscribeToUser", owner.Address);
        var admin = Tenant.Admin(_stack);
        await admin.SignInAsync();
        await using var adminHub = Hub(admin.AccessToken);
        await adminHub.StartAsync();
        await adminHub.InvokeAsync("SubscribeToVm", vmId);

        await owner.DeleteVmAsync(vmId);
        await Stack.Eventually("the owner's live updates", TimeSpan.FromSeconds(10), () => Task.FromResult(
            ownerSaw().Contains(vmId) && dashboardSaw().Contains(vmId)));
        Assert.Empty(strangerSaw());
    }

    [Fact]
    public async Task Terminal_and_files_open_only_for_the_owner_and_only_to_that_vm()
    {
        var (owner, vmId, stranger) = await RunningVmAndStrangerAsync();

        foreach (var kind in new[] { "terminal", "sftp" })
        {
            // Without a ticket nothing opens, also not the old way with everything in the address.
            Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync(kind, vmId, $"user=root&password=x&token={owner.AccessToken}"));
            Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync(kind, vmId, $"ticket={new string('0', 32)}"));
        }

        // Only the owner gets one.
        using var nobodysApi = _stack.NewClient();
        using var strangersApi = stranger.Api();
        Assert.Equal(HttpStatusCode.Unauthorized, (await LogInAsync(nobodysApi, vmId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await LogInAsync(strangersApi, vmId)).StatusCode);

        // The owner gets the VM's own SSH, whatever address they ask for.
        string? address = null;
        await Stack.Eventually("the VM's address from its node", VmTimeout, async () =>
            (address = (await owner.GetVmAsync(vmId)).GetProperty("vm").GetProperty("networkConfig")
                .TryGetProperty("privateIp", out var ip) ? ip.GetString() : null) is not null);
        using var api = owner.Api();
        var ticket = "";
        foreach (var (user, more) in new[] { ("root", ""), ("root", "&ip=203.0.113.9&port=2222"), ("root", "&IP=203.0.113.9&Port=2222"), ("root&ip=203.0.113.9&port=2222&y=1", "") })
        {
            ticket = (await Tenant.ReadAsync(await LogInAsync(api, vmId, user), "login")).GetProperty("data").GetProperty("ticket").GetString()!;
            Assert.Contains($"@{address}:22.", await FirstTerminalTextAsync(vmId, $"ticket={ticket}{more}"));
        }
        // It worked once.
        Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync("terminal", vmId, $"ticket={ticket}"));

        await owner.DeleteVmAsync(vmId);
    }

    private async Task<(Tenant Owner, string VmId, Tenant Stranger)> RunningVmAndStrangerAsync()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var stranger = new Tenant(_stack);
        await stranger.SignInAsync();
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        return (owner, vmId, stranger);
    }

    private HubConnection Hub(string? token) => new HubConnectionBuilder()
        .WithUrl(new Uri(_stack.OrchestratorUrl, "/hub/orchestrator"),
            options => options.AccessTokenProvider = () => Task.FromResult(token))
        .Build();

    /// <summary>Collect the VM ids of the status events that arrive.</summary>
    private static Func<IReadOnlyCollection<string>> Listen(HubConnection hub)
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<string>();
        hub.On<JsonElement>("VmStatusChanged", e => seen.Enqueue(e.GetProperty("vmId").GetString()!));
        return () => seen.ToArray();
    }

    private static Task<HttpResponseMessage> LogInAsync(HttpClient api, string vmId, string user = "root") =>
        api.PostAsJsonAsync($"/api/vms/{vmId}/login", new { user, password = "x" });

    private Uri ProxyUrl(string kind, string vmId, string query) => new($"ws://{_stack.OrchestratorUrl.Authority}/api/{kind}-proxy/{vmId}?{query}");

    private async Task<HttpStatusCode> RefusedAsync(string kind, string vmId, string query)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(ProxyUrl(kind, vmId, query), default));
        return socket.HttpStatusCode;
    }

    private async Task<string> FirstTerminalTextAsync(string vmId, string query)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(ProxyUrl("terminal", vmId, query), timeout.Token);
        var buffer = new byte[4096];
        var got = await socket.ReceiveAsync(buffer, timeout.Token);
        return Encoding.UTF8.GetString(buffer, 0, got.Count);
    }
}
