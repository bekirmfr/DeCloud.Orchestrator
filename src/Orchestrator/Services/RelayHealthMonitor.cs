using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Checks every relay each minute. A relay that has not answered for
/// <see cref="SilenceLimit"/> is marked Offline; each node behind it then moves to
/// another relay at its next heartbeat (NodeService.SyncCgnatStateFromHeartbeatAsync).
/// </summary>
public class RelayHealthMonitor : BackgroundService
{
    private readonly DataStore _dataStore;
    private readonly IWireGuardManager _wireGuardManager;
    private readonly HttpClient _httpClient;
    private readonly ILogger<RelayHealthMonitor> _logger;

    private readonly Dictionary<string, Dictionary<string, DateTime>> _peerRegistrationTimestamps = new();
    private readonly object _timestampLock = new();

    // Health check interval
    private static readonly TimeSpan HealthCheckInterval = TimeSpan.FromMinutes(1);

    // Prevents premature removal of peers that are still being configured on relay VM
    private static readonly TimeSpan PeerRegistrationGracePeriod = TimeSpan.FromSeconds(30);

    // Grace period for newly deployed relays to fully initialize
    private static readonly TimeSpan RelayInitializationTimeout = TimeSpan.FromMinutes(10);

    // Timeout for individual health checks
    private static readonly TimeSpan HealthCheckTimeout = TimeSpan.FromSeconds(10);

    // Replacing a relay VM takes a bit over 2 minutes; its nodes should wait for that
    // rather than move.
    private static readonly TimeSpan SilenceLimit = TimeSpan.FromMinutes(5);

    // Since when each relay has not answered. Kept only in memory: after a restart of
    // the orchestrator the count starts again, so a restart cannot move nodes.
    private readonly Dictionary<string, DateTime> _silentSince = new();

    // What each relay had counted when it was last asked. Also only in memory: after a
    // restart the next check is the first one.
    private readonly Dictionary<string, RelayCounters> _counters = new();

    public RelayHealthMonitor(
        DataStore dataStore,
        IWireGuardManager wireGuardManager,
        HttpClient httpClient,
        ILogger<RelayHealthMonitor> logger)
    {
        _dataStore = dataStore;
        _wireGuardManager = wireGuardManager;
        _httpClient = httpClient;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _logger.LogInformation("🔍 Relay health monitor starting (with self-healing)");

        // Wait for system to initialize
        await Task.Delay(TimeSpan.FromMinutes(1), ct);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await CheckAllRelaysAsync(ct);
                await Task.Delay(HealthCheckInterval, ct);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in relay health monitor");
                await Task.Delay(TimeSpan.FromMinutes(5), ct);
            }
        }
    }

    private async Task CheckAllRelaysAsync(CancellationToken ct)
    {
        // The nodes in memory are only those that send heartbeats. A dead server's relay is
        // in the database, and it is the one to notice; once it is Offline there is no
        // more to learn until its node is back.
        var active = _dataStore.GetActiveNodes().ToDictionary(n => n.Id);
        var silentNodes = (await _dataStore.GetAllNodesAsync())
            .Where(n => !active.ContainsKey(n.Id) && n.RelayInfo?.Status != RelayStatus.Offline);
        var relayNodes = active.Values.Concat(silentNodes)
            .Where(n => n.RelayInfo != null &&
                        n.RelayInfo.Status != RelayStatus.Initializing)
            .ToList();

        _logger.LogDebug("Checking health of {Count} relay nodes", relayNodes.Count);

        foreach (var relay in relayNodes)
        {
            await CheckRelayHealthAsync(relay, ct);
        }
    }

    private async Task CheckRelayHealthAsync(Node relay, CancellationToken ct)
    {
        if (relay.RelayInfo == null)
        {
            _logger.LogWarning("Relay node {NodeId} has null RelayInfo", relay.Id);
            return;
        }

        // Skip health checks for newly deployed relays (grace period)
        var relayAge = DateTime.UtcNow - relay.RegisteredAt;
        if (relay.RelayInfo.Status == RelayStatus.Initializing)
        {
            var remainingTimeout = RelayInitializationTimeout - relayAge;

            _logger.LogDebug(
                "Relay {RelayId} is initializing (age: {Age:mm\\:ss}, timeout period: {Timeout:mm\\:ss} remaining)",
                relay.Id, relayAge, remainingTimeout);

            return;
        }

        try
        {
            // Use relay VM's WireGuard tunnel IP — guard against empty string,
            // which ?? does not catch (only catches null).
            var tunnelIp = !string.IsNullOrEmpty(relay.RelayInfo.TunnelIp)
                ? relay.RelayInfo.TunnelIp
                : relay.RelayInfo.RelaySubnet > 0
                    ? $"10.20.{relay.RelayInfo.RelaySubnet}.254"
                    : "10.20.0.254";

            var healthUrl = $"http://{tunnelIp}:8080/health";

            _logger.LogDebug(
                "Checking relay {RelayId} health at {HealthUrl} (subnet {Subnet}, age: {Age:mm\\:ss})",
                relay.Id, healthUrl, relay.RelayInfo.RelaySubnet, relayAge);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(HealthCheckTimeout);

            var response = await _httpClient.GetAsync(healthUrl, cts.Token);

            // ========================================================
            // HEALTH CHECK SUCCEEDED - Relay VM is responding
            // ========================================================
            if (response.IsSuccessStatusCode)
            {
                bool wasRecovering = relay.RelayInfo.Status != RelayStatus.Active;
                _silentSince.Remove(relay.Id);

                relay.RelayInfo.Status = RelayStatus.Active;
                relay.RelayInfo.LastHealthCheck = DateTime.UtcNow;

                await ReconcileRelayStateAsync(relay, ct);
                await _dataStore.SaveNodeAsync(relay);

                if (wasRecovering)
                {
                    _logger.LogInformation(
                        "✓ Relay {RelayId} recovered → Active - reconciliation complete",
                        relay.Id);

                    // Trigger re-registration for all connected nodes
                    foreach (var nodeId in relay.RelayInfo.ConnectedNodeIds.ToList())
                    {
                        var node = await _dataStore.GetNodeAsync(nodeId);
                        if (node != null)
                        {
                            _logger.LogDebug(
                                "Re-ensuring peer registration for node {NodeId} on recovered relay {RelayId}",
                                nodeId, relay.Id);
                        }
                    }
                }
            }
            // ========================================================
            // HEALTH CHECK FAILED - Relay VM not responding
            // ========================================================
            else
            {
                await NoAnswerAsync(relay, $"status {(int)response.StatusCode}", ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await NoAnswerAsync(relay, ex is OperationCanceledException
                ? $"no answer within {HealthCheckTimeout.TotalSeconds:F0} s" : ex.Message, ct);
        }
    }

    /// <summary>
    /// The relay did not answer, for whatever reason: a timeout says as much as a refused
    /// connection. Repairs our own side of the tunnel, and marks the relay Offline once
    /// it has been silent for <see cref="SilenceLimit"/>.
    /// </summary>
    private async Task NoAnswerAsync(Node relay, string reason, CancellationToken ct)
    {
        if (!_silentSince.TryGetValue(relay.Id, out var since))
            _silentSince[relay.Id] = since = DateTime.UtcNow;
        var silence = DateTime.UtcNow - since;

        _logger.LogWarning(
            "Relay {RelayId} did not answer ({Reason}), silent for {Silence:hh\\:mm\\:ss}",
            relay.Id, reason, silence);

        if (!await _wireGuardManager.HasRelayPeerAsync(relay, ct) &&
            await _wireGuardManager.AddRelayPeerAsync(relay, ct))
        {
            _logger.LogInformation("✓ Added relay {RelayId} as WireGuard peer (self-healing)", relay.Id);
        }

        // Its node may have come back during the check: don't save over what it reported.
        relay = await _dataStore.GetNodeAsync(relay.Id) ?? relay;
        if (relay.RelayInfo == null) return;
        relay.RelayInfo.Status = silence >= SilenceLimit ? RelayStatus.Offline : RelayStatus.Degraded;
        relay.RelayInfo.LastHealthCheck = DateTime.UtcNow;
        await _dataStore.SaveNodeAsync(relay);
    }

    /// <summary>
    /// Verify that WireGuard handshake has been established with relay
    /// </summary>
    private async Task<bool> VerifyHandshakeAsync(Node relay, CancellationToken ct)
    {
        if (relay.RelayInfo == null || string.IsNullOrEmpty(relay.RelayInfo.WireGuardPublicKey))
        {
            return false;
        }

        try
        {
            // Query WireGuard for peer handshake info
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wg",
                    Arguments = "show wg-relay-client latest-handshakes",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            process.Start();

            var output = await process.StandardOutput.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            if (process.ExitCode != 0)
            {
                return false;
            }

            // Parse output: format is "publickey\ttimestamp"
            var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);

            foreach (var line in lines)
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && parts[0] == relay.RelayInfo.WireGuardPublicKey)
                {
                    // Check if handshake is recent (within last 5 minutes)
                    if (long.TryParse(parts[1], out var timestamp))
                    {
                        var handshakeTime = DateTimeOffset.FromUnixTimeSeconds(timestamp);
                        var age = DateTime.UtcNow - handshakeTime.UtcDateTime;

                        if (age < TimeSpan.FromMinutes(5))
                        {
                            _logger.LogDebug(
                                "Relay {RelayId} handshake: {Age:mm\\:ss} ago",
                                relay.Id, age);
                            return true;
                        }
                        else
                        {
                            _logger.LogDebug(
                                "Relay {RelayId} handshake is stale: {Age:mm\\:ss} ago",
                                relay.Id, age);
                            return false;
                        }
                    }
                }
            }

            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to verify handshake for relay {RelayId}", relay.Id);
            return false;
        }
    }

    /// <summary>
    /// Reconcile orchestrator's relay state with actual relay VM state
    /// Queries relay API to get real peer list and syncs database
    /// </summary>
    private async Task ReconcileRelayStateAsync(Node relay, CancellationToken ct)
    {
        try
        {
            var relayTunnelIp = relay.RelayInfo?.TunnelIp
                ?? (relay.RelayInfo?.RelaySubnet > 0
                    ? $"10.20.{relay.RelayInfo.RelaySubnet}.254"
                    : "10.20.0.254");

            var apiUrl = $"http://{relayTunnelIp}:8080/api/relay/wireguard";

            var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var response = await httpClient.GetAsync(apiUrl, ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Could not query relay {RelayId} for state reconciliation: {Status}",
                    relay.Id, response.StatusCode);
                return;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var doc = System.Text.Json.JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("peers", out var peersArray))
            {
                _logger.LogWarning("Relay API response missing 'peers' property");
                return;
            }

            var counters = RelayCounters.Read(peersArray, DateTime.UtcNow);
            if (_counters.TryGetValue(relay.Id, out var before))
                relay.RelayInfo!.Traffic = RelayTraffic.Between(before, counters, relay.RelayInfo.Traffic);
            _counters[relay.Id] = counters;

            // ========================================
            // STEP 1: Get actual peer public keys from relay VM
            // ========================================
            var actualPeerKeys = new HashSet<string>();
            foreach (var peer in peersArray.EnumerateArray())
            {
                // relay-api v3.0.0 returns peer_type for each peer;
                // only cgnat-node peers count toward CGNAT reconciliation
                var peerType = peer.TryGetProperty("peer_type", out var pt)
                    ? pt.GetString()
                    : "cgnat-node"; // safe default for old relay-api without peer_type

                if (peerType != "cgnat-node")
                    continue;

                if (peer.TryGetProperty("public_key", out var pubKeyProp))
                {
                    var peerKey = pubKeyProp.GetString();
                    if (!string.IsNullOrEmpty(peerKey))
                        actualPeerKeys.Add(peerKey);
                }
            }

            _logger.LogInformation(
                "Relay {RelayId} has {ActualCount} actual CGNAT peers (orchestrator shows {DbCount})",
                relay.Id, actualPeerKeys.Count, relay.RelayInfo.ConnectedNodeIds.Count);

            // ========================================
            // STEP 2: Build map of node ID → WireGuard public key
            // ========================================
            var nodeKeyMap = new Dictionary<string, string>();

            foreach (var nodeId in relay.RelayInfo.ConnectedNodeIds.ToList())
            {
                var node = await _dataStore.GetNodeAsync(nodeId);
                if (node != null && !string.IsNullOrEmpty(node.CgnatInfo?.WireGuardConfig))
                {
                    var privateKeyMatch = System.Text.RegularExpressions.Regex.Match(
                        node.CgnatInfo.WireGuardConfig,
                        @"PrivateKey\s*=\s*([A-Za-z0-9+/=]+)");

                    if (privateKeyMatch.Success)
                    {
                        try
                        {
                            var privateKey = privateKeyMatch.Groups[1].Value.Trim();
                            var publicKey = await _wireGuardManager.DerivePublicKeyAsync(privateKey, ct);
                            nodeKeyMap[nodeId] = publicKey;
                        }
                        catch
                        {
                            _logger.LogWarning("Could not derive public key for node {NodeId}", nodeId);
                        }
                    }
                }
            }

            // ========================================
            // STEP 3 - Track registration timestamps and apply grace period
            // ========================================
            var now = DateTime.UtcNow;
            var nodesToRemove = new List<string>();

            lock (_timestampLock)
            {
                // Initialize tracking for this relay if not exists
                if (!_peerRegistrationTimestamps.ContainsKey(relay.Id))
                {
                    _peerRegistrationTimestamps[relay.Id] = new Dictionary<string, DateTime>();
                }

                var relayTimestamps = _peerRegistrationTimestamps[relay.Id];

                // Update timestamps for all currently connected nodes
                foreach (var nodeId in relay.RelayInfo.ConnectedNodeIds)
                {
                    if (!relayTimestamps.ContainsKey(nodeId))
                    {
                        // New node - record registration time
                        relayTimestamps[nodeId] = now;
                        _logger.LogDebug(
                            "Recording registration timestamp for node {NodeId} on relay {RelayId}",
                            nodeId, relay.Id);
                    }
                }

                // Check each node for removal, respecting grace period
                foreach (var kvp in nodeKeyMap)
                {
                    var nodeId = kvp.Key;
                    var publicKey = kvp.Value;

                    // Check if peer exists on relay VM
                    if (!actualPeerKeys.Contains(publicKey))
                    {
                        // Check if node is within grace period
                        if (relayTimestamps.TryGetValue(nodeId, out var registeredAt))
                        {
                            var age = now - registeredAt;

                            if (age < PeerRegistrationGracePeriod)
                            {
                                _logger.LogDebug(
                                    "Node {NodeId} not found on relay VM but within grace period " +
                                    "(age: {Age:F1}s / {Grace:F1}s) - skipping removal",
                                    nodeId, age.TotalSeconds, PeerRegistrationGracePeriod.TotalSeconds);
                                continue; // ✅ Skip removal - still within grace period
                            }
                        }

                        // Node is missing and past grace period (or no timestamp) - mark for removal
                        nodesToRemove.Add(nodeId);

                        _logger.LogWarning(
                            "Node {NodeId} in database but not on relay VM (past grace period) - " +
                            "removing from ConnectedNodeIds",
                            nodeId);
                    }
                }

                // Clean up timestamps for removed nodes
                foreach (var nodeId in nodesToRemove)
                {
                    relayTimestamps.Remove(nodeId);
                }

                // Clean up timestamps for nodes no longer in ConnectedNodeIds
                var staleTimestamps = relayTimestamps.Keys
                    .Where(nodeId => !relay.RelayInfo.ConnectedNodeIds.Contains(nodeId))
                    .ToList();

                foreach (var nodeId in staleTimestamps)
                {
                    relayTimestamps.Remove(nodeId);
                }
            }

            // ========================================
            // STEP 4: Apply fixes to database state
            // ========================================
            bool stateChanged = false;

            // Remove nodes that aren't actually connected (and past grace period)
            foreach (var nodeId in nodesToRemove)
            {
                relay.RelayInfo.ConnectedNodeIds.Remove(nodeId);
                stateChanged = true;
            }

            // Recalculate load based on actual connected nodes
            var correctLoad = relay.RelayInfo.ConnectedNodeIds.Count;

            if (relay.RelayInfo.CurrentLoad != correctLoad)
            {
                _logger.LogWarning(
                    "Relay {RelayId} CurrentLoad mismatch: DB={DbLoad}, Actual={ActualLoad} - correcting",
                    relay.Id, relay.RelayInfo.CurrentLoad, correctLoad);

                relay.RelayInfo.CurrentLoad = correctLoad;
                stateChanged = true;
            }

            // Save corrected state
            if (stateChanged)
            {
                await _dataStore.SaveNodeAsync(relay);

                _logger.LogInformation(
                    "✓ Reconciled relay {RelayId}: Removed {RemovedCount} ghost nodes, CurrentLoad={Load}",
                    relay.Id, nodesToRemove.Count, correctLoad);
            }
            else
            {
                _logger.LogDebug("Relay {RelayId} state is consistent - no changes needed", relay.Id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to reconcile relay {RelayId} state", relay.Id);
        }
    }
}