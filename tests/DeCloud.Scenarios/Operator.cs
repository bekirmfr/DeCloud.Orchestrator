using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nethereum.Signer;

namespace DeCloud.Scenarios;

/// <summary>A node operator with a made-up machine, and a new wallet unless one is given.</summary>
internal sealed class Operator
{
    private readonly Stack _stack;
    private readonly EthECKey _key;
    private readonly string _country, _region;
    private readonly string? _claimedAddress;
    private readonly string _machineId = Guid.NewGuid().ToString("N");

    /// <param name="claimedAddress">An internet address that the node says it has, wherever it can.</param>
    public Operator(Stack stack, string country = "ZZ", string region = "default", EthECKey? wallet = null, string? claimedAddress = null)
    {
        _claimedAddress = claimedAddress;
        _stack = stack;
        _key = wallet ?? EthECKey.GenerateKey();
        _country = country;
        _region = region;
    }

    /// <summary>Sign a fresh node declaration and register; returns the node id and its token.</summary>
    public async Task<(string NodeId, string Token)> RegisterAsync()
    {
        using var http = _stack.NewClient();
        if (_claimedAddress != null)
        {
            http.DefaultRequestHeaders.Add("X-Forwarded-For", _claimedAddress);
            http.DefaultRequestHeaders.Add("X-Real-IP", _claimedAddress);
        }
        var tos = (await http.GetFromJsonAsync<JsonElement>("/api/tos", Stack.Json)).GetProperty("data");
        var wallet = _key.GetPublicAddress();

        // Same text as cli/cli-decloud-node and the SimHost's OperatorDeclaration.
        var message =
$"""
DeCloud Node Declaration

Country:    {_country}
Region:     {_region}
Machine ID: {_machineId}
Wallet:     {wallet}
Terms of Service version: {tos.GetProperty("version").GetString()}
Terms of Service hash: {tos.GetProperty("hash").GetString()}
Timestamp:  {DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}

This signature attests that the operator of this wallet declares
the above DeCloud node to be located in the stated country and
network region, and that the operator has read and accepts the
DeCloud Terms of Service identified above. The orchestrator will
use this declaration for jurisdictional placement of tenant
workloads.
""".Replace("\r\n", "\n");

        var body = await Tenant.ReadAsync(await http.PostAsJsonAsync("/api/nodes/register", new
        {
            machineId = _machineId,
            name = "token-test",
            walletAddress = wallet,
            hardwareInventory = new { },
            agentVersion = "scenario-test",
            supportedImages = Array.Empty<string>(),
            publicIp = _claimedAddress ?? "",
            country = _country,
            region = _region,
            signature = new EthereumMessageSigner().EncodeUTF8AndSign(message, _key),
            message,
        }), "node registration");

        var data = body.GetProperty("data");
        return (data.GetProperty("nodeId").GetString()!, data.GetProperty("apiKey").GetString()!);
    }

    /// <summary>Call the node's own summary endpoint with a token.</summary>
    public async Task<HttpStatusCode> WhoAmIAsync(string token)
    {
        using var api = _stack.NewClient(token);
        return (await api.GetAsync("/api/nodes/me")).StatusCode;
    }
}
