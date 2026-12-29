using DeCloud.Orchestrator.Interfaces.CloudInit;
using DeCloud.Shared.Models;
using Orchestrator.Models;

namespace Orchestrator.Services.CloudInit.Resolvers.SystemVm.Relay;
/// <summary>
/// Resolves <c>__RELAY_CAPACITY__</c>: the most nodes the relay VM is made for. How many it
/// gets follows its node's line (<see cref="Node.RelaySeats"/>), which can change while it runs.
/// </summary>
public sealed class RelayCapacityResolver : IVariableResolver
{
    public string ResolverKey => "RELAY_CAPACITY";
    public VariableKind Kind => VariableKind.Static;

    public Task<string> ResolveAsync(ResolutionContext ctx, CancellationToken ct) =>
        Task.FromResult(RelayVmSpec.MaxNodes.ToString());
}
