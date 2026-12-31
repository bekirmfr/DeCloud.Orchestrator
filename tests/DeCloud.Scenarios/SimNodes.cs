using System.Diagnostics;
using System.Net.Http.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// The sim nodes, called as their operator does with the decloud CLI. The agent serves
/// that API to its own machine only, so each call is made inside the node's container.
/// </summary>
public static class SimNodes
{
    public static readonly string[] Containers =
        (Environment.GetEnvironmentVariable("DECLOUD_NODE_CONTAINERS") ?? "decloud-dev-node-1-1,decloud-dev-node-2-1")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>One call to a node's agent (SimHost local-call): the answer, or null if it was not a 2xx.</summary>
    public static Task<string?> CallAsync(string container, string method, string path) =>
        DockerAsync("exec", container, "dotnet", "DeCloud.NodeAgent.SimHost.dll", "local-call", method, path);

    /// <summary>Freezes a node, or lets it go on: it keeps its state, but answers nobody meanwhile.</summary>
    public static async Task FreezeAsync(string container, bool frozen) =>
        Assert.NotNull(await DockerAsync(frozen ? "pause" : "unpause", container));

    private static readonly string Orchestrator =
        Environment.GetEnvironmentVariable("DECLOUD_ORCHESTRATOR_CONTAINER") ?? "decloud-dev-orchestrator-1";

    /// <summary>Stops the orchestrator, or starts it again. Its database keeps running.</summary>
    public static async Task RunOrchestratorAsync(bool run) =>
        Assert.NotNull(await DockerAsync(run ? "start" : "stop", Orchestrator));

    /// <summary>
    /// A request with a node's token as the orchestrator gets it on the real server: from the web
    /// server on its own machine, which adds the caller's address at the end of X-Forwarded-For.
    /// </summary>
    public static async Task ThroughWebServerAsync(string forwardedFor, string token, string path, string json)
    {
        var request = $"POST {path} HTTP/1.0\r\nX-Forwarded-For: {forwardedFor}\r\nAuthorization: Bearer {token}\r\n" +
                      $"Content-Type: application/json\r\nContent-Length: {json.Length}\r\n\r\n{json}";
        Assert.Contains(" 200 ", await DockerAsync("exec", Orchestrator, "bash", "-c",
            "exec 3<>/dev/tcp/127.0.0.1/5000 && printf %s \"$1\" >&3 && head -1 <&3", "bash", request));
    }

    /// <summary>The node makes a new version of the VM's disk copy, with other blocks than before.</summary>
    public static async Task ChangeDiskAsync(string container, string vmId) =>
        Assert.NotNull(await DockerAsync("exec", container, "sh", "-c", $"rm $(find / -xdev -path '*/{vmId}/lazysync.json')"));

    /// <summary>Marks a VM as breaking its rules where it is. Only while the orchestrator is stopped, or it overwrites this.</summary>
    public static async Task FlagNonCompliantAsync(string vmId) =>
        Assert.Contains("1", await DockerAsync("exec", "decloud-dev-mongo-1", "mongosh", "--quiet", "decloud_dev", "--eval",
            $"db.vms.updateOne({{_id: '{vmId}'}}, {{$set: {{NonCompliantSince: new Date(), NonComplianceReason: 'scenario test'}}}}).modifiedCount"));

    /// <summary>As if the owner of the VM had not accepted the new terms of its node for 24 hours. Restarts the orchestrator.</summary>
    public static Task EndTermsGraceAsync(Stack stack, string vmId) =>
        ChangeDatabaseAsync(stack, $"db.vms.updateOne({{_id: '{vmId}'}}, {{$set: {{MoveForTermsAt: new Date()}}}}).modifiedCount", "1");

    /// <summary>
    /// As if one node were behind the other's relay, or no longer. There is no relay VM here, so the
    /// orchestrator gives the relay up after a few minutes of silence. Restarts the orchestrator.
    /// </summary>
    public static Task PutBehindRelayAsync(Stack stack, string nodeId, string relayNodeId, bool behind, bool relayWorks = true) =>
        ChangeDatabaseAsync(stack, behind
            ? $$"""
               const node = db.nodes.findOne({_id: '{{nodeId}}'});
               const nat = typeof node.HardwareInventory.Network.NatType === 'string' ? 'Symmetric' : 5;
               db.nodes.updateOne({_id: '{{relayNodeId}}'}, {$set: {RelayInfo: {
                 WireGuardPublicKey: 'there is no relay VM behind this key', TunnelIp: '10.20.250.250', RelaySubnet: 250, ConnectedNodeIds: ['{{nodeId}}'], CurrentLoad: 1,
                 Status: typeof nat === 'string' ? '{{(relayWorks ? "Active" : "Offline")}}' : {{(relayWorks ? 1 : 3)}} } } }).modifiedCount
               + db.nodes.updateOne({_id: '{{nodeId}}'}, {$set: {'HardwareInventory.Network.NatType': nat, CgnatInfo: {
                 AssignedRelayNodeId: '{{relayNodeId}}', TunnelIp: node.HardwareInventory.Network.PrivateIp} } }).modifiedCount
               """
            : $$"""
               const node = db.nodes.findOne({_id: '{{nodeId}}'});
               const none = typeof node.HardwareInventory.Network.NatType === 'string' ? 'None' : 1;
               db.nodes.updateOne({_id: '{{relayNodeId}}'}, {$unset: {RelayInfo: 1} }).modifiedCount
               + db.nodes.updateOne({_id: '{{nodeId}}'}, {$set: {'HardwareInventory.Network.NatType': none}, $unset: {CgnatInfo: 1} }).modifiedCount
               """, "2");

    /// <summary>As if the node were registered with another wallet. Restarts the orchestrator.</summary>
    public static Task ChangeNodeWalletAsync(Stack stack, string nodeId, string wallet) =>
        ChangeDatabaseAsync(stack, $"db.nodes.updateOne({{_id: '{nodeId}'}}, {{$set: {{WalletAddress: '{wallet}'}}}}).modifiedCount", "1");

    /// <summary>Give a customer credits for something they did, as the website's rewards will.</summary>
    public static async Task AddEarnedCreditsAsync(string userId, decimal credits, string text) =>
        Assert.Contains("true", await DockerAsync("exec", "decloud-dev-mongo-1", "mongosh", "--quiet", "decloud_dev", "--eval",
            $$"""
              db.creditEntries.insertOne({_id: 'earned:test:{{userId}}', UserId: '{{userId}}', Kind: 3, Text: '{{text}}',
                Amount: NumberDecimal('{{credits.ToString(System.Globalization.CultureInfo.InvariantCulture)}}'),
                TxHash: null, BlockNumber: NumberLong(0), CreatedAt: new Date()}).acknowledged
              """));

    /// <summary>
    /// Restarts the orchestrator on records as a newer release would leave them: every node, user,
    /// VM and template has a field that this version doesn't know, also inside the size of a VM.
    /// </summary>
    public static Task RestartOnRecordsOfNewerReleaseAsync(Stack stack) =>
        ChangeDatabaseAsync(stack, """
            for (const name of ['nodes', 'users', 'vms', 'vmTemplates'])
              db[name].updateMany({}, {$set: {OfNewerRelease: {Value: 1} } });
            db.vms.updateMany({}, {$set: {'Spec.OfNewerRelease': 1} });
            db.vmTemplates.updateMany({}, {$set: {'MinimumSpec.OfNewerRelease': 1} });
            db.vms.countDocuments({'Spec.OfNewerRelease': 1}) > 0 && db.vmTemplates.countDocuments({'MinimumSpec.OfNewerRelease': 1}) > 0
            """, "true");

    /// <summary>As if a VM of the customer had run for a moment: less than a USDC unit, and paid.</summary>
    public static async Task AddChargeAsync(string userId) =>
        Assert.Contains("true", await DockerAsync("exec", "decloud-dev-mongo-1", "mongosh", "--quiet", "decloud_dev", "--eval",
            $$"""
              db.usageRecords.insertOne({_id: 'test:{{Guid.NewGuid()}}', Kind: 1, VmId: 'test', UserId: '{{userId}}', NodeId: 'test',
                PeriodStart: new Date(), PeriodEnd: new Date(), TotalCost: NumberDecimal('0.0000001'), NodeShare: NumberDecimal('0'),
                PlatformFee: NumberDecimal('0.0000001'), SettledOnChain: true, CreatedAt: new Date()}).acknowledged
              """));

    /// <summary>Changes the database while the orchestrator is stopped, or it would overwrite the change.</summary>
    private static async Task ChangeDatabaseAsync(Stack stack, string script, string expected)
    {
        await RunOrchestratorAsync(false);
        try
        {
            Assert.Equal(expected, (await DockerAsync(
                "exec", "decloud-dev-mongo-1", "mongosh", "--quiet", "decloud_dev", "--eval", script))?.Trim());
        }
        finally
        {
            await RunOrchestratorAsync(true);
        }
        using var http = stack.NewClient();
        await Stack.Eventually("the orchestrator to be back", TimeSpan.FromMinutes(1), async () =>
        {
            try { return (await http.GetAsync("/health")).IsSuccessStatusCode; }
            catch (HttpRequestException) { return false; }
        });
    }

    /// <summary>What the node proves itself with to the orchestrator.</summary>
    public static async Task<string> TokenAsync(string container) =>
        (await DockerAsync("exec", container, "sed", "-n", "s/^API_KEY=//p", "/etc/decloud/credentials"))!.Trim();

    /// <summary>As the node's operator: asks other prices. One that is left out or 0 is the platform's default.</summary>
    public static async Task SetPriceAsync(Stack stack, string container, object pricing)
    {
        using var api = stack.NewClient(await TokenAsync(container));
        var answer = await api.PatchAsJsonAsync("/api/nodes/me/pricing", pricing);
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
    }

    public static async Task SetPricesAsync(Stack stack, object pricing)
    {
        foreach (var node in Containers) await SetPriceAsync(stack, node, pricing);
    }

    public static Task<string> OrchestratorLogAsync() => LogAsync(Orchestrator);

    /// <summary>What the node wrote to its log.</summary>
    public static async Task<string> LogAsync(string container) => (await DockerAsync("logs", container))!;

    private static async Task<string?> DockerAsync(params string[] args)
    {
        var psi = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        using var process = Process.Start(psi)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await errors;
        await process.WaitForExitAsync();
        return process.ExitCode == 0 ? output : null;
    }
}
