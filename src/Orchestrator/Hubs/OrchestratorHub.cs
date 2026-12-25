using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Orchestrator.Persistence;

namespace Orchestrator.Hubs;

/// <summary>
/// Live updates for signed-in customers. A client only chooses what to follow, and only
/// its own VMs and wallet (admins may follow any VM). The events themselves are sent by
/// the server (VmNotificationService); nothing a client sends here changes any state.
/// </summary>
[Authorize]
public class OrchestratorHub : Hub
{
    private readonly DataStore _dataStore;
    private readonly ILogger<OrchestratorHub> _logger;

    public OrchestratorHub(DataStore dataStore, ILogger<OrchestratorHub> logger)
    {
        _dataStore = dataStore;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        _logger.LogInformation("Client connected: {ConnectionId}", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogInformation("Client disconnected: {ConnectionId}", Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Subscribe to events for a specific VM
    /// </summary>
    public async Task SubscribeToVm(string vmId)
    {
        var vm = await _dataStore.GetVmAsync(vmId);

        // One answer for "does not exist" and "not yours", so ids can't be probed.
        if (vm == null || !(OwnsVm(vm.OwnerId) || Context.User!.IsInRole("Admin")))
            throw new HubException("VM not found");

        await Groups.AddToGroupAsync(Context.ConnectionId, $"vm:{vmId}");
        _logger.LogDebug("Client {ConnectionId} subscribed to VM {VmId}", Context.ConnectionId, vmId);
    }

    /// <summary>
    /// Unsubscribe from VM events
    /// </summary>
    public async Task UnsubscribeFromVm(string vmId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, $"vm:{vmId}");
    }

    /// <summary>
    /// Subscribe to the caller's own user-specific events
    /// </summary>
    public async Task SubscribeToUser(string userId)
    {
        if (string.IsNullOrEmpty(userId) || userId != CallerId)
            throw new HubException("Not allowed");

        await Groups.AddToGroupAsync(Context.ConnectionId, $"user:{userId}");
    }

    private string? CallerId => Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);

    private bool OwnsVm(string? ownerId) => !string.IsNullOrEmpty(ownerId) && ownerId == CallerId;
}
