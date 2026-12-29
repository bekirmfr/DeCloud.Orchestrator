using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A stranger opens a VM's web address and writes the path as they like. Caddy passes the
/// request to the node that has the VM; the node must serve that VM's website with it and
/// nothing else. The requests go out exactly as written (HttpClient would tidy ".." away).
/// With real VMs and a real website: lab recipe "security" (dev/lab).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class VisitorAttackTests
{
    /// <summary>A port no VM may use: the node's web forwarding answers for it by itself.</summary>
    private const int ClosedPort = 81;
    private const string ForwardingAnswer = "Port 81 is not allowed";

    /// <summary>From /api/vms/{id}/proxy/http/{port}/ up to the root of the node's API.</summary>
    private const int StepsUp = 6;

    private readonly Stack _stack;
    public VisitorAttackTests(Stack stack) => _stack = stack;

    public static TheoryData<string, string, string> Attacks()
    {
        var attacks = new TheoryData<string, string, string>();
        foreach (var up in new[] { "../", "%2e%2e/", ".%2e/", "%2E%2E/", "..%2f", "%2e%2e%2f" })
        {
            attacks.Add(up, "GET", "api/commands/health");
            attacks.Add(up, "POST", "api/commands/receive");
            attacks.Add(up, "POST", "api/ssh/sign-certificate");
            attacks.Add(up, "GET", "api/vms/{other}/proxy/http/81/");
            attacks.Add(up, "GET", "api/vms/{own}/proxy/http/82/");
            attacks.Add(up, "GET", "api/vms/{own}/proxy/health/81");
            attacks.Add(up, "GET", "api/vms/{own}/terminal?ip=192.168.122.1&user=root");
        }
        return attacks;
    }

    [Theory]
    [MemberData(nameof(Attacks))]
    public async Task No_path_leads_from_a_vms_address_into_the_node(string up, string method, string target)
    {
        var (host, own, other) = await SiteAsync();
        var path = "/" + string.Concat(Enumerable.Repeat(up, StepsUp)) + target.Replace("{own}", own).Replace("{other}", other);

        var (status, body) = await VisitAsync(host, method, path, method == "POST" ? "{}" : null);

        // Either the node refused at its door (403, nothing said), or the path stayed inside
        // the VM's own forwarding. Nothing else on the node may have answered.
        Assert.Equal(403, status);
        Assert.True(body.Length == 0 || body.Contains(ForwardingAnswer), $"{method} {path} answered: {body}");

        // Written plainly the path does arrive at the endpoint it names: the refusal is the node's.
        if (up == "../") Assert.Equal("", body);
    }

    [Theory]
    [InlineData("X-DeCloud-Agent-Key")]
    [InlineData("X-DeCloud-Tenant-Key")]
    public async Task A_visitor_cannot_bring_a_key(string header)
    {
        var (host, _, _) = await SiteAsync();
        var up = string.Concat(Enumerable.Repeat("../", StepsUp));

        var (status, body) = await VisitAsync(host, "GET", $"/{up}api/commands/health", null, (header, "00"));
        Assert.Equal((403, ""), (status, body));

        // Caddy puts its own proof in place of the visitor's, so the website still answers.
        (_, body) = await VisitAsync(host, "GET", "/", null, (header, "00"));
        Assert.Contains(ForwardingAnswer, body);
    }

    private static (string Host, string Own, string Other)? _site;
    private static readonly SemaphoreSlim Once = new(1, 1);

    /// <summary>Two customers with a VM each; the first one's web address, set to the closed port.</summary>
    private async Task<(string Host, string Own, string Other)> SiteAsync()
    {
        await Once.WaitAsync();
        try
        {
            if (_site != null) return _site.Value;
            var (tenant, own) = await RunningVmAsync();
            var (_, other) = await RunningVmAsync();
            using var api = tenant.Api();
            await Tenant.ReadAsync(await api.PatchAsJsonAsync(
                $"/api/central-ingress/vm/{own}/port", new { port = ClosedPort }), "web address's port");
            var ingress = await Tenant.ReadAsync(await api.GetAsync($"/api/central-ingress/vm/{own}"), "web address");
            var host = new Uri(ingress.GetProperty("data").GetProperty("defaultUrl").GetString()!).Host;

            await Stack.Eventually("the web address to lead to the VM's node", TimeSpan.FromMinutes(1), async () =>
                (await VisitAsync(host, "GET", "/")).Body.Contains(ForwardingAnswer));
            _site = (host, own, other);
            return _site.Value;
        }
        finally { Once.Release(); }
    }

    private async Task<(Tenant Tenant, string VmId)> RunningVmAsync()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        return (tenant, vmId);
    }

    /// <summary>One request to the stack's Caddy, sent as written. Answers the status and the body.</summary>
    private static async Task<(int Status, string Body)> VisitAsync(
        string host, string method, string path, string? json = null, params (string Name, string Value)[] headers)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, 8443);
        await using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
        await tls.AuthenticateAsClientAsync(host);

        var request = new StringBuilder($"{method} {path} HTTP/1.0\r\nHost: {host}\r\n");
        foreach (var (name, value) in headers) request.Append($"{name}: {value}\r\n");
        if (json != null) request.Append($"Content-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(json)}\r\n");
        request.Append("\r\n").Append(json);
        await tls.WriteAsync(Encoding.UTF8.GetBytes(request.ToString()));

        using var reader = new StreamReader(tls, Encoding.UTF8);
        var answer = await reader.ReadToEndAsync();
        var head = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        Assert.True(head > 0 && answer.StartsWith("HTTP/"), $"no answer to {method} {path}: {answer}");
        return (int.Parse(answer.AsSpan(9, 3)), answer[(head + 4)..]);
    }
}
