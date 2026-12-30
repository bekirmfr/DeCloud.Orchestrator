using System.Net;
using System.Text.Json;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using Orchestrator.Persistence;
using JsonOptions = DeCloud.Shared.Json.JsonOptions;

namespace Orchestrator.Services;

/// <summary>What a node said about a snapshot: how far it is, or why it refuses, in words for the VM's owner.</summary>
/// <param name="Unreachable">It gave no answer. Later it may.</param>
public sealed record SnapshotAnswer(SnapshotWork? Work, string? Refusal = null, bool Unreachable = false);

/// <summary>Has nodes take snapshots, and build the disk of a VM that goes back to one.</summary>
public sealed class SnapshotNodes(DataStore dataStore, NodeAgentKeys agentKeys, NodeAgentTls agentTls, ILogger<SnapshotNodes> logger)
{
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(30);

    public Task<SnapshotAnswer> TakeAsync(VmSnapshot s, CancellationToken ct) => AskAsync(s.NodeId, HttpMethod.Post, $"{s.VmId}/snapshots/{s.Id}", null, ct);

    public Task<SnapshotAnswer> TakenAsync(VmSnapshot s, CancellationToken ct) => AskAsync(s.NodeId, HttpMethod.Get, $"{s.VmId}/snapshots/{s.Id}", null, ct);

    public Task<SnapshotAnswer> BuildDiskAsync(VirtualMachine vm, VmSnapshot s, CancellationToken ct) =>
        AskAsync(vm.NodeId, HttpMethod.Post, $"{vm.Id}/snapshots/{s.Id}/disk", s.AsSource(), ct);

    public Task<SnapshotAnswer> DiskBuiltAsync(VirtualMachine vm, string snapshotId, CancellationToken ct) =>
        AskAsync(vm.NodeId, HttpMethod.Get, $"{vm.Id}/snapshots/{snapshotId}/disk", null, ct);

    private async Task<SnapshotAnswer> AskAsync(string? nodeId, HttpMethod method, string path, SnapshotSource? body, CancellationToken ct)
    {
        var silent = new SnapshotAnswer(null, "The VM's node can't be reached right now. Please try again later.", Unreachable: true);
        if (await dataStore.GetNodeAsync(nodeId) is not { } node || NodeAgentTls.AddressOf(node) is not { } address) return silent;
        try
        {
            using var request = new HttpRequestMessage(method, $"{address}/api/vms/{path}");
            if (body != null) request.Content = JsonContent.Create(body, options: JsonOptions.Wire);
            agentKeys.Apply(request.Headers, node);
            using var client = agentTls.Client(node, AnswerTime);
            using var response = await client.SendAsync(request, ct);
            return response.StatusCode switch
            {
                HttpStatusCode.OK => new SnapshotAnswer(await response.Content.ReadFromJsonAsync<SnapshotWork>(JsonOptions.Wire, ct)),
                HttpStatusCode.Conflict => new SnapshotAnswer(null,
                    (await response.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("error").GetString()),
                HttpStatusCode.NotFound => new SnapshotAnswer(null, "The VM is not on its node yet."),
                // An agent of an earlier release doesn't know this address, and serves unknown ones to nobody.
                HttpStatusCode.Forbidden => new SnapshotAnswer(null, "The VM's node can't do snapshots yet. Its operator has to update it."),
                _ => silent
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Node {NodeId} gave no answer about {Path}: {Error}", node.Id, path, ex.Message);
            return silent;
        }
    }
}
