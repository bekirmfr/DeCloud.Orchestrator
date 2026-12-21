using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Nethereum.Signer;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A node token works only while it is the node's current one. Registering again
/// issues a new token and must retire every earlier one; deregistering must retire
/// the last one. Played by a throwaway operator talking to the API directly, the
/// way `decloud register` and the agent do, so the simulated nodes are untouched.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class NodeTokenTests
{
    private readonly Stack _stack;
    public NodeTokenTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task Registering_again_retires_the_old_token_and_deregistering_retires_the_last()
    {
        var op = new Operator(_stack);

        var (nodeId, first) = await op.RegisterAsync();
        Assert.Equal(HttpStatusCode.OK, await op.WhoAmIAsync(first));

        var (sameNodeId, second) = await op.RegisterAsync();
        Assert.Equal(nodeId, sameNodeId);
        Assert.NotEqual(first, second);
        Assert.Equal(HttpStatusCode.Unauthorized, await op.WhoAmIAsync(first));
        Assert.Equal(HttpStatusCode.OK, await op.WhoAmIAsync(second));

        using (var api = _stack.NewClient(second))
            await Tenant.ReadAsync(
                await api.PostAsJsonAsync($"/api/nodes/{nodeId}/deregister", new { reason = "scenario test" }),
                "deregister");
        Assert.Equal(HttpStatusCode.Unauthorized, await op.WhoAmIAsync(second));
    }

    /// <summary>A node operator with a new wallet and a made-up machine.</summary>
    private sealed class Operator
    {
        private readonly Stack _stack;
        private readonly EthECKey _key = EthECKey.GenerateKey();
        private readonly string _machineId = Guid.NewGuid().ToString("N");

        public Operator(Stack stack) => _stack = stack;

        /// <summary>Sign a fresh node declaration and register; returns the node id and its token.</summary>
        public async Task<(string NodeId, string Token)> RegisterAsync()
        {
            using var http = _stack.NewClient();
            var tos = (await http.GetFromJsonAsync<JsonElement>("/api/tos", Stack.Json)).GetProperty("data");
            var wallet = _key.GetPublicAddress();

            // Same text as cli/cli-decloud-node and the SimHost's OperatorDeclaration.
            var message =
$"""
DeCloud Node Declaration

Country:    ZZ
Region:     default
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
                country = "ZZ",
                region = "default",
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
}
