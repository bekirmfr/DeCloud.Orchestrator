using System.Net;
using System.Security.Claims;
using DeCloud.Shared.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services;
using JsonOptions = DeCloud.Shared.Json.JsonOptions;

namespace Orchestrator.Controllers;

/// <summary>
/// The image of a VM's disk, for its owner only: it holds everything on the disk, passwords
/// and keys included, so not even an administrator gets it. The VM's node makes and keeps the
/// image. The download passes through here and nothing of it is stored.
/// </summary>
[ApiController]
[Route("api/vms/{vmId}/export")]
[Authorize]
public class VmExportController(
    DataStore dataStore, NodeAgentKeys agentKeys, NodeAgentTls agentTls, VmExportLinks links,
    ILogger<VmExportController> logger) : ControllerBase
{
    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(30);

    [HttpGet]
    public Task<ActionResult<ApiResponse<VmExport>>> Get(string vmId, CancellationToken ct) =>
        AskNodeAsync(vmId, HttpMethod.Get, ct);

    /// <summary>Makes a new image, in place of an earlier one.</summary>
    [HttpPost]
    public Task<ActionResult<ApiResponse<VmExport>>> Start(string vmId, CancellationToken ct) =>
        AskNodeAsync(vmId, HttpMethod.Post, ct);

    [HttpDelete]
    public Task<ActionResult<ApiResponse<VmExport>>> Delete(string vmId, CancellationToken ct) =>
        AskNodeAsync(vmId, HttpMethod.Delete, ct);

    /// <summary>An address that the browser can download the image from, for a day.</summary>
    [HttpPost("link")]
    public async Task<ActionResult<ApiResponse<VmExportLink>>> Link(string vmId, CancellationToken ct)
    {
        var answer = await AskNodeAsync(vmId, HttpMethod.Get, ct);
        if (answer.Value?.Data is not { } export) return answer.Result!;
        if (export is not { State: VmExportState.Ready, Sha256: { } sha256 })
            return Conflict(ApiResponse<VmExportLink>.Fail("NO_IMAGE", "There is no image of this VM. It may have expired."));
        return ApiResponse<VmExportLink>.Ok(new VmExportLink(links.For((await dataStore.GetVmAsync(vmId))!, sha256)));
    }

    /// <summary>The link stands for the login. In parts too, so that a broken download can go on.</summary>
    [HttpGet("file")]
    [AllowAnonymous]
    public async Task<IActionResult> Download(
        string vmId, [FromQuery(Name = VmExportLinks.Parameter)] string? key, CancellationToken ct)
    {
        if (await dataStore.GetVmAsync(vmId) is not { } vm || links.ImageOf(vm, key) is not { } sha256)
            return StatusCode(403, "This link has expired. Get a new one on the VM's page.");
        if (vm.ComplianceHold)
            return StatusCode(403, "This VM is administratively held.");
        if (await NodeAsync(vm) is not { } node)
            return StatusCode(503, "The VM's node can't be reached right now. Please try again later.");

        using var request = ToNode(node, HttpMethod.Get, $"{vmId}/export/file");
        // Only the image that the link is for, not a newer one: half of each would be useless.
        request.Headers.TryAddWithoutValidation(HeaderNames.IfMatch, $"\"{sha256}\"");
        foreach (var name in new[] { HeaderNames.Range, HeaderNames.IfRange })
            if (Request.Headers.TryGetValue(name, out var value)) request.Headers.TryAddWithoutValidation(name, value.ToString());
        try
        {
            // The time is only for the first answer; the image may take as long as it takes.
            using var client = agentTls.Client(node, AnswerTime);
            using var image = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (image.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable))
                return StatusCode(410, "This image is no longer there. Export the VM again on its page.");

            Response.StatusCode = (int)image.StatusCode;
            Response.ContentType = "application/octet-stream";
            Response.ContentLength = image.Content.Headers.ContentLength;
            Response.Headers.AcceptRanges = "bytes";
            Response.Headers.CacheControl = "no-store";
            if (image.Headers.ETag is { } tag) Response.Headers.ETag = tag.ToString();
            if (image.Content.Headers.ContentRange is { } range) Response.Headers.ContentRange = range.ToString();
            var name = new ContentDispositionHeaderValue("attachment");
            name.SetHttpFileName($"{vm.Name}.qcow2");
            Response.Headers.ContentDisposition = name.ToString();
            await image.Content.CopyToAsync(Response.Body, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            if (!ct.IsCancellationRequested)
                logger.LogWarning("The image of VM {VmId} broke off on its way from node {NodeId}: {Error}", vmId, node.Id, ex.Message);
            if (!Response.HasStarted) return StatusCode(503, "The VM's node can't be reached right now. Please try again later.");
            HttpContext.Abort(); // the browser must not take a part for the whole
        }
        return new EmptyResult();
    }

    private async Task<ActionResult<ApiResponse<VmExport>>> AskNodeAsync(string vmId, HttpMethod method, CancellationToken ct)
    {
        ObjectResult Refuse(int status, string code, string message) => StatusCode(status, ApiResponse<VmExport>.Fail(code, message));

        // One answer for "does not exist" and "not yours".
        if (await dataStore.GetVmAsync(vmId) is not { } vm || vm.OwnerId != User.FindFirstValue(ClaimTypes.NameIdentifier))
            return Refuse(404, "NOT_FOUND", "VM not found");
        if (method == HttpMethod.Post)
        {
            if (vm.ComplianceHold) return Refuse(403, "VM_HELD", "This VM is administratively held.");
            if (vm.Move != null) return Refuse(409, "MIGRATING", "The VM is being migrated. Export it when it has arrived.");
            if (vm.Upgrade != null) return Refuse(409, "UPGRADING", "The VM is being upgraded. Export it when that is done.");
        }
        if (await NodeAsync(vm) is not { } node)
            return Refuse(503, "NODE_UNREACHABLE", "The VM's node can't be reached right now.");
        try
        {
            using var request = ToNode(node, method, $"{vmId}/export");
            using var client = agentTls.Client(node, AnswerTime);
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return ApiResponse<VmExport>.Ok((await response.Content.ReadFromJsonAsync<VmExport>(JsonOptions.Wire, ct))!);

            return response.StatusCode switch
            {
                // An agent of an earlier release doesn't know this address, and serves unknown ones to nobody.
                HttpStatusCode.Forbidden => Refuse(501, "NOT_SUPPORTED", "The VM's node can't export VMs yet."),
                HttpStatusCode.Conflict => Refuse(409, "EXPORT_REFUSED",
                    (await response.Content.ReadFromJsonAsync<NodeRefusal>(JsonOptions.Wire, ct))!.Error),
                HttpStatusCode.NotFound => Refuse(409, "NOT_ON_NODE", "The VM is not on its node yet."),
                _ => Refuse(502, "NODE_ERROR", "The VM's node could not answer.")
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Node {NodeId} gave no answer about the image of VM {VmId}: {Error}", node.Id, vmId, ex.Message);
            return Refuse(503, "NODE_UNREACHABLE", "The VM's node can't be reached right now.");
        }
    }

    private async Task<Node?> NodeAsync(VirtualMachine vm) =>
        !string.IsNullOrEmpty(vm.NodeId) && await dataStore.GetNodeAsync(vm.NodeId) is { } node &&
        NodeAgentTls.AddressOf(node) != null ? node : null;

    private HttpRequestMessage ToNode(Node node, HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, $"{NodeAgentTls.AddressOf(node)}/api/vms/{path}");
        agentKeys.Apply(request.Headers, node);
        return request;
    }

    private record NodeRefusal(string Error);

    public record VmExportLink(string Url);
}
