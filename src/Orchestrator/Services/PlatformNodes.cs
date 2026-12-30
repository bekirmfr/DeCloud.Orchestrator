using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Which nodes are DeCloud's own: those whose earnings go to the company wallet or to the
/// admin's. Earned credits (<see cref="Models.Payment.CreditEntryKind.Earned"/>) are only good
/// there. Anywhere else a customer could rent a VM on their own node with credits they got for
/// free, and withdraw them as earnings.
/// </summary>
public sealed class PlatformNodes(DataStore dataStore, PaymentConfig payment, IConfiguration configuration)
{
    private readonly string[] _wallets =
        new[] { payment.CompanyWalletAddress, configuration["Admin:WalletAddress"] }
            .Where(w => !string.IsNullOrWhiteSpace(w)).Select(w => w!.Trim()).ToArray();

    /// <summary>
    /// A node behind somebody else's relay is not: that relay is paid a part of what the node
    /// earns. An unknown relay counts as somebody else's.
    /// </summary>
    public bool IsOwn(Node? node) =>
        node != null && HasOwnWallet(node)
        && (node.CgnatInfo?.AssignedRelayNodeId is not { Length: > 0 } relayId
            || dataStore.ActiveNodes.TryGetValue(relayId, out var relay) && HasOwnWallet(relay));

    public async Task<bool> IsOwnAsync(string? nodeId) =>
        !string.IsNullOrEmpty(nodeId) && IsOwn(await dataStore.GetNodeAsync(nodeId));

    private bool HasOwnWallet(Node node) => _wallets.Contains(node.WalletAddress, StringComparer.OrdinalIgnoreCase);
}
