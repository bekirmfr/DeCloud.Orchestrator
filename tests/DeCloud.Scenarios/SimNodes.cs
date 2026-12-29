using System.Diagnostics;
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
    public static async Task EndTermsGraceAsync(Stack stack, string vmId)
    {
        await RunOrchestratorAsync(false);
        try
        {
            Assert.Contains("1", await DockerAsync("exec", "decloud-dev-mongo-1", "mongosh", "--quiet", "decloud_dev", "--eval",
                $"db.vms.updateOne({{_id: '{vmId}'}}, {{$set: {{MoveForTermsAt: new Date()}}}}).modifiedCount"));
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
