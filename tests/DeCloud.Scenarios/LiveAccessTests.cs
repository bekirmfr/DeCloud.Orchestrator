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
            Assert.Equal(HttpStatusCode.Unauthorized, await RefusedAsync(kind, vmId, token: null));
            Assert.Equal(HttpStatusCode.NotFound, await RefusedAsync(kind, vmId, stranger.AccessToken));
        }

        // The owner gets the VM's own SSH, whatever address they ask for.
        string? address = null;
        await Stack.Eventually("the VM's address from its node", VmTimeout, async () =>
            (address = (await owner.GetVmAsync(vmId)).GetProperty("vm").GetProperty("networkConfig")
                .TryGetProperty("privateIp", out var ip) ? ip.GetString() : null) is not null);
        foreach (var attempt in new[] { "", "&ip=203.0.113.9&port=2222", "&IP=203.0.113.9&Port=2222", "&x%26ip%3D203.0.113.9%26port%3D2222%26y=1" })
            Assert.Contains($"@{address}:22.", await FirstTerminalTextAsync(vmId, owner.AccessToken!, attempt));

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

    private Uri ProxyUrl(string kind, string vmId, string? token, string more = "") => new(
        $"ws://{_stack.OrchestratorUrl.Authority}/api/{kind}-proxy/{vmId}?user=root&password=x{more}"
        + (token is null ? "" : $"&token={token}"));

    private async Task<HttpStatusCode> RefusedAsync(string kind, string vmId, string? token)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(ProxyUrl(kind, vmId, token), default));
        return socket.HttpStatusCode;
    }

    private async Task<string> FirstTerminalTextAsync(string vmId, string token, string more)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(ProxyUrl("terminal", vmId, token, more), timeout.Token);
        var buffer = new byte[4096];
        var got = await socket.ReceiveAsync(buffer, timeout.Token);
        return Encoding.UTF8.GetString(buffer, 0, got.Count);
    }
}
