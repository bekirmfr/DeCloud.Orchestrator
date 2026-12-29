using System.Text.RegularExpressions;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using Orchestrator.Persistence;
using Orchestrator.Services.SystemVm;

namespace Orchestrator.Services;

/// <summary>
/// Manages relay node infrastructure
/// </summary>
public interface IRelayNodeService
{
    /// <summary>
    /// Check if a node is eligible to be a relay
    /// </summary>
    bool IsEligibleForRelay(Node node);

    /// <summary>
    /// Find the best relay node for a CGNAT node
    /// </summary>
    Task<Node?> FindBestRelayForCgnatNodeAsync(Node cgnatNode, CancellationToken ct = default);

    /// <summary>
    /// Assign a CGNAT node to a relay
    /// </summary>
    /// 
    Task<bool> AssignCgnatNodeToRelayAsync(Node cgnatNode, Node relayNode, CancellationToken ct = default);

    /// <summary>Brings a node's stored tunnel setup, from an earlier version, up to date.</summary>
    Task RenewWireGuardConfigAsync(Node cgnatNode);

    /// <summary>
    /// Finds an available relay and assigns it to the specified node asynchronously.
    /// </summary>
    Task FindAndAssignNewRelayAsync(Node node, CancellationToken ct);
    /// <summary>
    /// Asynchronously removes the specified CGNAT node from the given relay node.
    /// </summary>
    Task<bool> RemoveCgnatNodeFromRelayAsync(Node cgnatNode, Node relayNode, CancellationToken ct = default);
    Task<bool> EnsurePeerRegisteredAsync(Node cgnatNode, Node relayNode, CancellationToken ct = default);
}

/// <summary>
/// Manages relay node infrastructure
/// </summary>
public class RelayNodeService : IRelayNodeService
{
    private readonly DataStore _dataStore;
    private readonly IServiceProvider _serviceProvider;
    private readonly IWireGuardManager _wireGuardManager;
    private readonly ICentralIngressService _ingressService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IObligationEligibility _eligibility;
    private readonly ILogger<RelayNodeService> _logger;

    public RelayNodeService(
        DataStore dataStore,
        IServiceProvider serviceProvider,
        IWireGuardManager wireGuardManager,
        ICentralIngressService ingressService,
        IHttpClientFactory httpClientFactory,
        IObligationEligibility eligibility,
        ILogger<RelayNodeService> logger)
    {
        _dataStore = dataStore;
        _serviceProvider = serviceProvider;
        _wireGuardManager = wireGuardManager;
        _ingressService = ingressService;
        _httpClientFactory = httpClientFactory;
        _eligibility = eligibility;
        _logger = logger;
    }

    /// <summary>
    /// Check if a node is eligible to be a relay
    /// </summary>
    public bool IsEligibleForRelay(Node node)
    {
        var result = _eligibility.CheckRelay(node);

        if (result.IsEligible)
        {
            _logger.LogInformation(
                "Node {NodeId} is ELIGIBLE for relay service",
                node.Id);
        }
        else
        {
            _logger.LogDebug(
                "Node {NodeId} not eligible for relay: {Reasons}",
                node.Id, string.Join("; ", result.FailureReasons));
        }

        return result.IsEligible;
    }

    /// <summary>
    /// Find the best relay node for a CGNAT node
    /// </summary>
    public async Task<Node?> FindBestRelayForCgnatNodeAsync(
        Node cgnatNode,
        CancellationToken ct = default)
    {
        var relayNodes = _dataStore.GetActiveNodes()
            .Where(n => 
                n.Status == NodeStatus.Online &&
                n.RelayInfo != null &&
                n.RelayInfo.Status == RelayStatus.Active &&
                n.RelayInfo.CurrentLoad < n.RelaySeats)
            .ToList();

        if (!relayNodes.Any())
        {
            _logger.LogWarning("No available relay nodes for CGNAT node {NodeId}", cgnatNode.Id);
            return null;
        }

        // Score relays based on:
        // 1. Geographic proximity (same region = higher score)
        // 2. Current load (lower load = higher score)
        // 3. Capacity headroom

        var scoredRelays = relayNodes.Select(relay => new
        {
            Node = relay,
            Score = CalculateRelayScore(relay, cgnatNode)
        })
        .OrderByDescending(x => x.Score)
        .ToList();

        var bestRelay = scoredRelays.First().Node;

        _logger.LogInformation(
            "Selected relay {RelayId} for CGNAT node {CgnatId} " +
            "(Region: {Region}, Load: {Load}/{Capacity}, Score: {Score:F2})",
            bestRelay.Id, cgnatNode.Id,
            bestRelay.Locality.Region, bestRelay.RelayInfo!.CurrentLoad,
            bestRelay.RelaySeats, scoredRelays.First().Score);

        return bestRelay;
    }

    private double CalculateRelayScore(Node relayNode, Node cgnatNode)
    {
        var score = 100.0;

        // Geographic proximity (50 points max)
        if (relayNode.Locality.Region == cgnatNode.Locality.Region)
            score += 50;
        else if (relayNode.Locality.Zone == cgnatNode.Locality.Zone)
            score += 25;

        // Load factor (30 points max)
        var loadPercent = (double)relayNode.RelayInfo!.CurrentLoad / relayNode.RelaySeats;
        score += (1.0 - loadPercent) * 30;

        // Capacity headroom (20 points max)
        var headroom = relayNode.RelaySeats - relayNode.RelayInfo.CurrentLoad;
        score += Math.Min(headroom / 5.0, 20.0);

        return score;
    }

    /// <summary>
    /// Assign a CGNAT node to a relay
    /// </summary>
    public async Task<bool> AssignCgnatNodeToRelayAsync(
        Node cgnatNode,
        Node relayNode,
        CancellationToken ct = default)
    {
        if (relayNode.RelayInfo == null || relayNode.RelayInfo.Status != RelayStatus.Active)
        {
            _logger.LogError("Cannot assign to inactive relay {RelayId}", relayNode.Id);
            return false;
        }

        // A node that already is on this relay keeps its seat, also when the line got slower.
        if (relayNode.RelayInfo.CurrentLoad >= relayNode.RelaySeats &&
            !relayNode.RelayInfo.ConnectedNodeIds.Contains(cgnatNode.Id))
        {
            _logger.LogError("Relay {RelayId} at full capacity", relayNode.Id);
            return false;
        }

        try
        {
            // Allocate tunnel IP for CGNAT node (scans used IPs to avoid collision)
            var tunnelIp = await AllocateTunnelIpAsync(relayNode);

            // Generate WireGuard configuration
            var wgConfig = await GenerateWireGuardConfigAsync(cgnatNode, relayNode, tunnelIp, ct);

            // Initialize CGNAT info
            var baseDomain = _ingressService.BaseDomain ?? "vms.decloud.app";
            cgnatNode.CgnatInfo = new CgnatNodeInfo
            {
                AssignedRelayNodeId = relayNode.Id,
                TunnelIp = tunnelIp,
                WireGuardConfig = wgConfig,
                PublicEndpoint = $"https://relay-{relayNode.Locality.Region}-{relayNode.Id[..8]}.{baseDomain}",
                TunnelStatus = TunnelStatus.Connecting,
                LastHandshake = null,
                // The CGNAT node's NodeAgent has no local relay obligation, so it
                // cannot read the relay's fail-closed add-peer token. Deliver it here
                // (same token the orchestrator uses for the host add-peer), so the
                // node can authenticate its own system-VM peer registrations.
                RelayApiToken = relayNode.SystemVmObligations
                    .FirstOrDefault(o => o.Role == SystemVmRole.Relay)?.AuthToken
            };

            // Register CGNAT node with relay VM's WireGuard server
            var registered = await RegisterCgnatNodeWithRelayAsync(cgnatNode, relayNode, tunnelIp, ct);
            if (!registered)
            {
                _logger.LogWarning(
                    "Failed to register CGNAT node {NodeId} with relay VM - " +
                    "node will receive config but relay may not accept connection",
                    cgnatNode.Id);
            }

            // Update relay load
            if (!relayNode.RelayInfo.ConnectedNodeIds.Contains(cgnatNode.Id))
            {
                relayNode.RelayInfo.ConnectedNodeIds.Add(cgnatNode.Id);
                relayNode.RelayInfo.CurrentLoad = relayNode.RelayInfo.ConnectedNodeIds.Count;
            }

            // Save both nodes
            await _dataStore.SaveNodeAsync(cgnatNode);
            await _dataStore.SaveNodeAsync(relayNode);

            _logger.LogInformation(
                "Assigned CGNAT node {CgnatId} to relay {RelayId} " +
                "(Tunnel IP: {TunnelIp}, Relay load: {Load}/{Capacity})",
                cgnatNode.Id, relayNode.Id, tunnelIp,
                relayNode.RelayInfo.CurrentLoad, relayNode.RelaySeats);

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to assign CGNAT node {CgnatId} to relay {RelayId}",
                cgnatNode.Id, relayNode.Id);
            return false;
        }
    }

    /// <summary>
    /// Find best available relay and assign node to it
    /// </summary>
    public async Task FindAndAssignNewRelayAsync(
        Node node,
        CancellationToken ct)
    {
        _logger.LogInformation(
            "Finding new relay for CGNAT node {NodeId}",
            node.Id);

        var newRelay = await FindBestRelayForCgnatNodeAsync(node, ct);

        if (newRelay == null)
        {
            _logger.LogWarning(
                "No available relay found for CGNAT node {NodeId} - node will retry on next heartbeat",
                node.Id);
            return;
        }

        var success = await AssignCgnatNodeToRelayAsync(node, newRelay, ct);

        if (!success)
        {
            _logger.LogWarning(
                "Failed to assign CGNAT node {NodeId} to new relay {RelayId} - will retry on next heartbeat",
                node.Id, newRelay.Id);
        }
    }

    /// <summary>
    /// Allocate tunnel IP for CGNAT node within relay's subnet.
    /// Scans ConnectedNodeIds to find actually-used octets, avoiding collisions
    /// when nodes disconnect and rejoin (load-counter approach would reuse IPs).
    /// Format: 10.20.{relaySubnet}.{2-197}
    /// .198-.199 reserved for DHT VMs, .254 for relay gateway.
    /// </summary>
    private async Task<string> AllocateTunnelIpAsync(Node relayNode)
    {
        if (relayNode.RelayInfo == null)
        {
            throw new InvalidOperationException("Relay node has no RelayInfo");
        }

        var relaySubnet = relayNode.RelayInfo.RelaySubnet;
        if (relaySubnet == 0)
        {
            _logger.LogWarning(
                "Relay {RelayId} has no subnet assigned, using subnet 0",
                relayNode.Id);
        }

        // Collect octets already in use by scanning connected nodes' tunnel IPs
        var usedOctets = new HashSet<int>();
        var prefix = $"10.20.{relaySubnet}.";

        foreach (var connectedNodeId in relayNode.RelayInfo.ConnectedNodeIds)
        {
            var connectedNode = await _dataStore.GetNodeAsync(connectedNodeId);
            var ip = connectedNode?.CgnatInfo?.TunnelIp;
            if (ip != null && ip.StartsWith(prefix))
            {
                var lastOctet = ip[prefix.Length..];
                if (int.TryParse(lastOctet, out var octet))
                    usedOctets.Add(octet);
            }
        }

        // IPs in relay's subnet:
        // .1 = reserved
        // .2 - .197 = available for CGNAT nodes (196 IPs)
        // .198-.199 = reserved for DHT VMs (regional fallback / co-located)
        // .200-.253 = reserved for DHT VMs on CGNAT hosts (200 + hostOctet)
        // .254 = relay VM gateway
        for (int octet = 2; octet <= 197; octet++)
        {
            if (!usedOctets.Contains(octet))
            {
                var tunnelIp = $"10.20.{relaySubnet}.{octet}";

                _logger.LogDebug(
                    "Allocated tunnel IP {TunnelIp} for CGNAT node on relay {RelayId} (subnet {Subnet}, used {Used}/{Max})",
                    tunnelIp, relayNode.Id, relaySubnet, usedOctets.Count, 196);

                return tunnelIp;
            }
        }

        throw new InvalidOperationException(
            $"Relay {relayNode.Id} (subnet 10.20.{relaySubnet}.0/24) has reached capacity " +
            $"(196 CGNAT nodes per relay, currently: {usedOctets.Count} in use)");
    }

    /// <summary>The node's side of the tunnel: everything in its setup before the relay's [Peer] part.</summary>
    internal static string TunnelInterface(string privateKey, string address)
    {
        // The interface of libvirt's default network, which every VM on a node is attached to.
        const string vms = "virbr0";

        // 10.20.0.0/16 is for nodes and system VMs, and those VMs have tunnels of their own. So a
        // VM answers callers from the tunnel, but starts nothing into it. The rule is in mangle,
        // which comes before every accepting rule, also those that libvirt puts first at a restart.
        const string answersOnly = $"FORWARD -i {vms} -o %i -m conntrack ! --ctstate ESTABLISHED,RELATED -j DROP";

        // What comes through the tunnel straight to a VM (system VMs) takes the node's address, so that
        // the answer finds its way back. Visitors of an opened port keep the relay's: to a VM the
        // node's address means the node itself, and "SSH key only" lets that one use the password.
        const string masquerade = $"POSTROUTING -o {vms} -m conntrack ! --ctstate DNAT -j MASQUERADE";

        return $"""
            [Interface]
            PrivateKey = {privateKey}
            Address = {address}

            # Enable IP forwarding for routing traffic between tunnel and VMs
            PostUp = sysctl -w net.ipv4.ip_forward=1
            PostUp = sysctl -w net.ipv4.conf.all.forwarding=1

            # From the tunnel to the VMs, and their answers; a VM starts nothing into the tunnel
            PostUp = iptables -t mangle -A {answersOnly}
            PostUp = iptables -A FORWARD -i %i -o {vms} -j ACCEPT
            PostUp = iptables -A FORWARD -i {vms} -o %i -j ACCEPT

            # NAT for traffic between tunnel and VM network, but not for visitors of an opened port
            PostUp = iptables -t nat -A {masquerade}

            # Cleanup rules on shutdown (with error suppression)
            PreDown = iptables -t mangle -D {answersOnly} 2>/dev/null || true
            PreDown = iptables -D FORWARD -i %i -o {vms} -j ACCEPT 2>/dev/null || true
            PreDown = iptables -D FORWARD -i {vms} -o %i -j ACCEPT 2>/dev/null || true
            PreDown = iptables -t nat -D {masquerade} 2>/dev/null || true


            """.ReplaceLineEndings("\n");
    }

    /// <summary>A stored tunnel setup with today's rules; its key, address and relay stay. Null if there is nothing to renew.</summary>
    internal static string? Renewed(string? setup)
    {
        var peer = setup?.IndexOf("[Peer]", StringComparison.Ordinal) ?? -1;
        if (peer < 0) return null;
        var key = Regex.Match(setup![..peer], @"^PrivateKey = (\S+)", RegexOptions.Multiline);
        var address = Regex.Match(setup[..peer], @"^Address = (\S+)", RegexOptions.Multiline);
        if (!key.Success || !address.Success) return null;
        var renewed = TunnelInterface(key.Groups[1].Value, address.Groups[1].Value) + setup[peer..];
        return renewed == setup ? null : renewed;
    }

    public async Task RenewWireGuardConfigAsync(Node cgnatNode)
    {
        // The setup is written once, when the node gets its relay. This brings earlier ones up to
        // date; the node rebuilds its tunnel when it sees the difference.
        if (Renewed(cgnatNode.CgnatInfo?.WireGuardConfig) is not { } renewed) return;
        cgnatNode.CgnatInfo!.WireGuardConfig = renewed;
        await _dataStore.SaveNodeAsync(cgnatNode);
        _logger.LogInformation("Renewed the tunnel setup of CGNAT node {NodeId}", cgnatNode.Id);
    }

    private async Task<string> GenerateWireGuardConfigAsync(
        Node cgnatNode,
        Node relayNode,
        string tunnelIp,
        CancellationToken ct = default)
    {
        try
        {
            // ========================================
            // STEP 1: Validate relay has a public key
            // ========================================
            if (relayNode.RelayInfo == null)
            {
                throw new InvalidOperationException(
                    $"Relay node {relayNode.Id} has no RelayInfo configured");
            }

            if (string.IsNullOrWhiteSpace(relayNode.RelayInfo.WireGuardPublicKey))
            {
                throw new InvalidOperationException(
                    $"Relay node {relayNode.Id} is missing WireGuard public key. " +
                    "This relay may have been created before the WireGuard key generation fix. " +
                    "Please redeploy the relay VM or manually configure its WireGuard public key.");
            }

            // ========================================
            // STEP 2: Reuse or generate private key for CGNAT node
            // ========================================
            // The private key is a node's permanent WireGuard identity.
            // Re-generating it on every re-assignment (relay failover, mismatch)
            // causes the relay to see a new peer each time: old key evicted →
            // new key added → handshake gap → Grace Period churn.
            // Only generate a fresh key on first-ever assignment (no existing config).
            var existingPrivateKey = ExtractPrivateKeyFromExistingConfig(cgnatNode.CgnatInfo?.WireGuardConfig);
            var privateKey = existingPrivateKey ?? await GenerateWireGuardPrivateKeyAsync(ct);

            // ========================================
            // STEP 3: Build configuration with real keys
            // ========================================
            var config = TunnelInterface(privateKey, $"{tunnelIp}/24") + $@"[Peer]
PublicKey = {relayNode.RelayInfo.WireGuardPublicKey}
Endpoint = {relayNode.RelayInfo.WireGuardEndpoint}
AllowedIPs = 10.20.0.0/16
PersistentKeepalive = 25";

            _logger.LogInformation(
                "Generated WireGuard config for CGNAT node {CgnatId} → Relay {RelayId} " +
                "(Tunnel IP: {TunnelIp})",
                cgnatNode.Id, relayNode.Id, tunnelIp);

            return config;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to generate WireGuard config for CGNAT node {CgnatId}",
                cgnatNode.Id);
            throw;
        }
    }

    /// <summary>
    /// Extract the PrivateKey field from an existing WireGuard config string.
    /// Returns null if the config is absent or does not contain a PrivateKey line.
    /// </summary>
    private static string? ExtractPrivateKeyFromExistingConfig(string? wgConfig)
    {
        if (string.IsNullOrEmpty(wgConfig))
            return null;

        foreach (var line in wgConfig.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("PrivateKey", StringComparison.OrdinalIgnoreCase))
            {
                var idx = trimmed.IndexOf('=');
                if (idx >= 0)
                    return trimmed[(idx + 1)..].Trim();
            }
        }

        return null;
    }

    /// <summary>
    /// Generate a WireGuard private key using the wg command
    /// </summary>
    private async Task<string> GenerateWireGuardPrivateKeyAsync(CancellationToken ct)
    {
        try
        {
            var process = new System.Diagnostics.Process
            {
                StartInfo = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "wg",
                    Arguments = "genkey",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            process.Start();
            var output = await process.StandardOutput.ReadToEndAsync(ct);
            var error = await process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Failed to generate WireGuard private key: {error}");
            }

            return output.Trim();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute 'wg genkey'");
            throw new InvalidOperationException(
                "WireGuard tools not available. Install: apt install wireguard-tools", ex);
        }
    }

    /// <summary>
    /// Register CGNAT node with relay VM's WireGuard server
    /// Calls the relay VM's API to add the node as a peer
    /// </summary>
    private async Task<bool> RegisterCgnatNodeWithRelayAsync(
        Node cgnatNode,
        Node relayNode,
        string tunnelIp,
        CancellationToken ct = default)
    {
        try
        {
            // Get CGNAT node's WireGuard public key from config
            var wgConfig = cgnatNode.CgnatInfo?.WireGuardConfig;
            if (string.IsNullOrEmpty(wgConfig))
            {
                _logger.LogError(
                    "Cannot register CGNAT node {NodeId}: No WireGuard config",
                    cgnatNode.Id);
                return false;
            }

            // Extract public key from config
            var publicKeyMatch = System.Text.RegularExpressions.Regex.Match(
                wgConfig,
                @"PrivateKey\s*=\s*([A-Za-z0-9+/=]+)");

            if (!publicKeyMatch.Success)
            {
                _logger.LogError(
                    "Cannot extract WireGuard key from CGNAT node {NodeId} config",
                    cgnatNode.Id);
                return false;
            }

            // Generate public key from private key
            var privateKey = publicKeyMatch.Groups[1].Value.Trim();
            var publicKey = await _wireGuardManager.ExtractPublicKeyFromConfigAsync(
                wgConfig,
                ct);  // ✅ Uses WireGuardManager

            if (string.IsNullOrEmpty(publicKey))
            {
                _logger.LogError(
                    "Cannot extract WireGuard public key from config for node {NodeId}",
                    cgnatNode.Id);
                return false;
            }

            // Call relay VM's API to add peer
            // Use relay's actual tunnel IP from RelayInfo
            var relayTunnelIp = relayNode.RelayInfo?.TunnelIp ?? "10.20.0.254";
            var relayApiUrl = $"http://{relayTunnelIp}:8080/api/relay/add-peer";

            var payload = new
            {
                public_key = publicKey,
                tunnel_ip = tunnelIp,
                allowed_ips = $"{tunnelIp}/32",
                persistent_keepalive = 25,
                description = $"CGNAT node {cgnatNode.Name} ({cgnatNode.Id})",
                // peer_type + parent_node_id give the dashboard a uniform grouping
                // key. CGNAT peer's parent_node_id is itself; system VMs owned by
                // this CGNAT node carry the same value. Without these fields the
                // relay-api falls back to "cgnat-node" + null and the dashboard
                // can't group the node's system VMs underneath it.
                peer_type = "cgnat-node",
                parent_node_id = cgnatNode.Id
            };

            _logger.LogInformation(
                "Registering CGNAT node {NodeId} with relay {RelayId} at {ApiUrl}",
                cgnatNode.Id, relayNode.Id, relayApiUrl);

            var httpClient = _httpClientFactory.CreateClient("RelayApi");
            httpClient.Timeout = TimeSpan.FromSeconds(10);
            httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                    relayNode.SystemVmObligations
                        .FirstOrDefault(o => o.Role == SystemVmRole.Relay)?.AuthToken ?? string.Empty);
            var content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json");

            var response = await httpClient.PostAsync(relayApiUrl, content, ct);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "✓ CGNAT node {NodeId} registered with relay {RelayId}",
                    cgnatNode.Id, relayNode.Id);
                return true;
            }
            else
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning(
                    "Failed to register CGNAT node {NodeId} with relay {RelayId}: {Error}",
                    cgnatNode.Id, relayNode.Id, error);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error registering CGNAT node {NodeId} with relay {RelayId}",
                cgnatNode.Id, relayNode.Id);
            return false;
        }
    }

    /// <summary>
    /// Remove CGNAT node from relay VM WireGuard peers
    /// IMPROVED: Always update database, even if API call fails
    /// Relay reconciliation will clean up the actual peer eventually
    /// </summary>
    public async Task<bool> RemoveCgnatNodeFromRelayAsync(
        Node cgnatNode,
        Node relayNode,
        CancellationToken ct)
    {
        try
        {
            // =====================================================================
            // STEP 1: Derive public key from node's WireGuard config
            // =====================================================================
            if (string.IsNullOrEmpty(cgnatNode.CgnatInfo?.WireGuardConfig))
            {
                _logger.LogWarning(
                    "Cannot remove CGNAT node {NodeId} from relay {RelayId} - no WireGuard config",
                    cgnatNode.Id, relayNode.Id);

                // ✅ Still clean up database even without API call
                await CleanupDatabaseState(cgnatNode, relayNode);
                return false;
            }

            var privateKeyMatch = System.Text.RegularExpressions.Regex.Match(
                cgnatNode.CgnatInfo.WireGuardConfig,
                @"PrivateKey\s*=\s*([A-Za-z0-9+/=]+)");

            if (!privateKeyMatch.Success)
            {
                _logger.LogWarning(
                    "Cannot derive public key for CGNAT node {NodeId} - cannot remove from relay",
                    cgnatNode.Id);

                // ✅ Still clean up database even without API call
                await CleanupDatabaseState(cgnatNode, relayNode);
                return false;
            }

            var privateKey = privateKeyMatch.Groups[1].Value.Trim();
            var publicKey = await _wireGuardManager.DerivePublicKeyAsync(privateKey, ct);

            // =====================================================================
            // STEP 2: Try to remove via API (short timeout)
            // =====================================================================
            var relayTunnelIp = relayNode.RelayInfo?.TunnelIp
                ?? (relayNode.RelayInfo?.RelaySubnet > 0
                    ? $"10.20.{relayNode.RelayInfo.RelaySubnet}.254"
                    : "10.20.0.254");

            var relayApiUrl = $"http://{relayTunnelIp}:8080/api/relay/remove-peer";

            var payload = new
            {
                public_key = publicKey,
                tunnel_ip = cgnatNode.CgnatInfo.TunnelIp,
                node_id = cgnatNode.Id
            };

            _logger.LogInformation(
                "Removing CGNAT node {NodeId} from relay {RelayId} (pubkey: {PubKey})",
                cgnatNode.Id, relayNode.Id, publicKey.Substring(0, 16) + "...");

            bool apiSuccess = false;
            string apiError = null;

            try
            {
                // =====================================================================
                // ✅ CRITICAL FIX: Short timeout (3s instead of 10s)
                // =====================================================================
                // Rationale:
                // - If relay is unreachable, fail fast
                // - Don't block heartbeat processing for 10+ seconds
                // - Reconciliation will clean up the actual peer later
                // =====================================================================
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));

                var httpClient = _httpClientFactory.CreateClient("RelayApi");
                httpClient.Timeout = TimeSpan.FromSeconds(3);
                httpClient.DefaultRequestHeaders.Authorization =
                    new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                        relayNode.SystemVmObligations
                            .FirstOrDefault(o => o.Role == SystemVmRole.Relay)?.AuthToken ?? string.Empty);
                var content = new StringContent(
                    System.Text.Json.JsonSerializer.Serialize(payload),
                    System.Text.Encoding.UTF8,
                    "application/json");

                var response = await httpClient.PostAsync(relayApiUrl, content, cts.Token);
                apiSuccess = response.IsSuccessStatusCode;

                if (!apiSuccess)
                {
                    apiError = await response.Content.ReadAsStringAsync(ct);
                }
            }
            catch (OperationCanceledException)
            {
                apiError = "Timeout after 3 seconds";
                _logger.LogWarning(
                    "Timeout removing CGNAT node {NodeId} from relay {RelayId} - relay may be unreachable",
                    cgnatNode.Id, relayNode.Id);
            }
            catch (Exception ex)
            {
                apiError = ex.Message;
                _logger.LogWarning(ex,
                    "Error calling relay API to remove node {NodeId} from relay {RelayId}",
                    cgnatNode.Id, relayNode.Id);
            }

            // =====================================================================
            // STEP 3: ALWAYS update database (even if API failed)
            // =====================================================================
            // ✅ CRITICAL FIX: Don't let API failures block database cleanup
            // =====================================================================
            // Rationale:
            // - Database is source of truth for orchestrator
            // - Relay reconciliation will sync actual WireGuard state later
            // - Failing to update DB causes nodes to get stuck
            // =====================================================================
            await CleanupDatabaseState(cgnatNode, relayNode);

            if (apiSuccess)
            {
                _logger.LogInformation(
                    "✓ CGNAT node {NodeId} removed from relay {RelayId} (API + Database)",
                    cgnatNode.Id, relayNode.Id);
                return true;
            }
            else
            {
                _logger.LogWarning(
                    "✓ CGNAT node {NodeId} removed from database (relay {RelayId}) but API call failed: {Error}. " +
                    "Relay reconciliation will clean up the actual peer.",
                    cgnatNode.Id, relayNode.Id, apiError);
                return true; // ✅ Return true - database is updated
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error removing CGNAT node {NodeId} from relay {RelayId}",
                cgnatNode.Id, relayNode.Id);

            // ✅ Try to clean up database even on exception
            try
            {
                await CleanupDatabaseState(cgnatNode, relayNode);
                _logger.LogInformation(
                    "Database cleanup succeeded despite API error for node {NodeId}",
                    cgnatNode.Id);
            }
            catch (Exception dbEx)
            {
                _logger.LogError(dbEx,
                    "Failed to cleanup database after removal error for node {NodeId}",
                    cgnatNode.Id);
            }

            return false;
        }
    }

    /// <summary>
    /// Helper: Clean up database state for both relay and cgnat node after peer removal.
    /// Clears relay's ConnectedNodeIds/load AND cgnat node's CgnatInfo so the next
    /// heartbeat doesn't re-detect the same (now-invalid) relay assignment and loop.
    /// </summary>
    private async Task CleanupDatabaseState(Node cgnatNode, Node relayNode)
    {
        // ── 1. Clean relay side ────────────────────────────────────────────────
        if (relayNode.RelayInfo?.ConnectedNodeIds != null)
        {
            bool needsRelaySave = false;

            if (relayNode.RelayInfo.ConnectedNodeIds.Remove(cgnatNode.Id))
                needsRelaySave = true;

            var correctLoad = relayNode.RelayInfo.ConnectedNodeIds.Count;
            if (relayNode.RelayInfo.CurrentLoad != correctLoad)
            {
                relayNode.RelayInfo.CurrentLoad = correctLoad;
                needsRelaySave = true;
            }

            if (needsRelaySave)
            {
                await _dataStore.SaveNodeAsync(relayNode);
                _logger.LogDebug(
                    "Database cleanup: Removed node {NodeId} from relay {RelayId}, CurrentLoad={Load}",
                    cgnatNode.Id, relayNode.Id, correctLoad);
            }
        }

        // ── 2. Clean cgnat node side ───────────────────────────────────────────
        // CRITICAL: Clear CgnatInfo so the next heartbeat does NOT detect the same
        // invalid relay and loop. A fresh assignment will be created by
        // FindAndAssignNewRelayAsync when a relay becomes available.
        if (cgnatNode.CgnatInfo != null)
        {
            cgnatNode.CgnatInfo = null;
            await _dataStore.SaveNodeAsync(cgnatNode);
            _logger.LogInformation(
                "Database cleanup: Cleared CgnatInfo for node {NodeId} (was assigned to relay {RelayId})",
                cgnatNode.Id, relayNode.Id);
        }
    }

    /// <summary>
    /// Ensure CGNAT node peer is registered on relay VM (idempotent)
    /// Uses existing tunnel IP and WireGuard config from orchestrator state
    /// Does NOT create new assignment - just ensures peer exists on relay
    /// ✅ NOW UPDATES ConnectedNodeIds in MongoDB for consistency
    /// </summary>
    /// <remarks>
    /// This method is idempotent and can be called multiple times safely.
    /// It will:
    /// 1. Check if peer already exists on relay (returns true immediately if found)
    /// 2. If not found, register peer using EXISTING tunnel IP from node.CgnatInfo
    /// 3. Update ConnectedNodeIds in MongoDB to keep DB in sync with relay VM state
    /// 4. Never allocates new tunnel IP or generates new WireGuard config
    /// </remarks>
    /// <returns>True if peer is confirmed registered (either existed or just added)</returns>
    public async Task<bool> EnsurePeerRegisteredAsync(
        Node cgnatNode,
        Node relayNode,
        CancellationToken ct = default)
    {
        try
        {
            // ========================================
            // VALIDATION: Check we have existing assignment
            // ========================================
            if (string.IsNullOrEmpty(cgnatNode.CgnatInfo?.TunnelIp) ||
                string.IsNullOrEmpty(cgnatNode.CgnatInfo?.WireGuardConfig))
            {
                _logger.LogWarning(
                    "Cannot ensure peer registration - node {NodeId} has no existing tunnel IP or config",
                    cgnatNode.Id);
                return false;
            }

            // ========================================
            // EXTRACT: Get public key from existing WireGuard config
            // ========================================
            var wgConfig = cgnatNode.CgnatInfo.WireGuardConfig;
            var publicKeyMatch = System.Text.RegularExpressions.Regex.Match(
                wgConfig,
                @"PrivateKey\s*=\s*([A-Za-z0-9+/=]+)");

            if (!publicKeyMatch.Success)
            {
                _logger.LogWarning(
                    "Cannot extract WireGuard private key from node {NodeId} config",
                    cgnatNode.Id);
                return false;
            }

            var privateKey = publicKeyMatch.Groups[1].Value.Trim();
            var publicKey = await _wireGuardManager.ExtractPublicKeyFromConfigAsync(
                cgnatNode.CgnatInfo.WireGuardConfig,
                ct);

            if (string.IsNullOrEmpty(publicKey))
            {
                _logger.LogWarning(
                    "Cannot extract public key from node {NodeId} config",
                    cgnatNode.Id);
                return false;
            }

            // ========================================
            // SETUP: Get relay API endpoint
            // ========================================
            var relayTunnelIp = relayNode.RelayInfo?.TunnelIp
                ?? (relayNode.RelayInfo?.RelaySubnet > 0
                    ? $"10.20.{relayNode.RelayInfo.RelaySubnet}.254"
                    : "10.20.0.254");
            var checkUrl = $"http://{relayTunnelIp}:8080/api/relay/wireguard";

            // ========================================
            // STEP 1: Check if peer already exists (idempotency)
            // ========================================
            try
            {
                var httpClient = _httpClientFactory.CreateClient("RelayApi");
                httpClient.Timeout = TimeSpan.FromSeconds(5);
                var checkResponse = await httpClient.GetAsync(checkUrl, ct);

                if (checkResponse.IsSuccessStatusCode)
                {
                    var peersJson = await checkResponse.Content.ReadAsStringAsync(ct);
                    var peersDoc = System.Text.Json.JsonDocument.Parse(peersJson);

                    if (peersDoc.RootElement.TryGetProperty("peers", out var peersArray))
                    {
                        foreach (var peer in peersArray.EnumerateArray())
                        {
                            if (peer.TryGetProperty("public_key", out var pubKeyProp))
                            {
                                var peerKey = pubKeyProp.GetString();

                                // Found our peer - already registered!
                                if (peerKey == publicKey)
                                {
                                    _logger.LogDebug(
                                        "✓ Peer already exists for node {NodeId} on relay {RelayId} (Tunnel IP: {TunnelIp})",
                                        cgnatNode.Id, relayNode.Id, cgnatNode.CgnatInfo.TunnelIp);

                                    // =====================================================================
                                    // Even if peer exists on relay VM, ensure DB is synced
                                    // =====================================================================
                                    // This handles the case where reconciliation removed the node from
                                    // ConnectedNodeIds but the peer still exists on the relay VM
                                    // =====================================================================
                                    if (!relayNode.RelayInfo.ConnectedNodeIds.Contains(cgnatNode.Id))
                                    {
                                        relayNode.RelayInfo.ConnectedNodeIds.Add(cgnatNode.Id);
                                        relayNode.RelayInfo.CurrentLoad = relayNode.RelayInfo.ConnectedNodeIds.Count;

                                        await _dataStore.SaveNodeAsync(relayNode);

                                        _logger.LogInformation(
                                            "✓ Synced ConnectedNodeIds for relay {RelayId}: added {NodeId}, CurrentLoad={Load}",
                                            relayNode.Id, cgnatNode.Id, relayNode.RelayInfo.CurrentLoad);
                                    }

                                    return true; // ✅ Peer exists and DB is synced
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex,
                    "Could not check existing peers on relay {RelayId} - will attempt registration",
                    relayNode.Id);
                // Continue to registration step
            }

            // ========================================
            // STEP 2: Peer doesn't exist - register it with EXISTING config
            // ========================================
            _logger.LogInformation(
                "Peer not found - registering node {NodeId} with EXISTING config (Tunnel IP: {TunnelIp})",
                cgnatNode.Id, cgnatNode.CgnatInfo.TunnelIp);

            var addPeerUrl = $"http://{relayTunnelIp}:8080/api/relay/add-peer";
            var payload = new
            {
                public_key = publicKey,
                tunnel_ip = cgnatNode.CgnatInfo.TunnelIp,  // ✅ CRITICAL: Use EXISTING tunnel IP
                allowed_ips = $"{cgnatNode.CgnatInfo.TunnelIp}/32",
                persistent_keepalive = 25,
                description = $"CGNAT node {cgnatNode.Name} ({cgnatNode.Id})",
                // peer_type + parent_node_id give the dashboard a uniform grouping
                // key. Mirrors RegisterCgnatNodeWithRelayAsync above — heartbeats
                // travelling this self-healing path must carry the same identity
                // so the relay-api's metadata stays consistent across re-registers.
                peer_type = "cgnat-node",
                parent_node_id = cgnatNode.Id
            };

            var httpClient2 = _httpClientFactory.CreateClient("RelayApi");
            httpClient2.Timeout = TimeSpan.FromSeconds(10);
            httpClient2.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer",
                    relayNode.SystemVmObligations
                        .FirstOrDefault(o => o.Role == SystemVmRole.Relay)?.AuthToken ?? string.Empty);
            var content = new StringContent(
                System.Text.Json.JsonSerializer.Serialize(payload),
                System.Text.Encoding.UTF8,
                "application/json");

            var response = await httpClient2.PostAsync(addPeerUrl, content, ct);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "✓ Registered peer for node {NodeId} on relay {RelayId} (reused existing tunnel IP: {TunnelIp})",
                    cgnatNode.Id, relayNode.Id, cgnatNode.CgnatInfo.TunnelIp);

                // =====================================================================
                // Update ConnectedNodeIds in MongoDB
                // =====================================================================
                // Without this, the peer exists on relay VM but orchestrator's
                // ConnectedNodeIds stays empty, causing reconciliation mismatch
                // and repeated peer registration attempts on every heartbeat
                // =====================================================================
                if (!relayNode.RelayInfo.ConnectedNodeIds.Contains(cgnatNode.Id))
                {
                    relayNode.RelayInfo.ConnectedNodeIds.Add(cgnatNode.Id);
                    relayNode.RelayInfo.CurrentLoad = relayNode.RelayInfo.ConnectedNodeIds.Count;

                    await _dataStore.SaveNodeAsync(relayNode);

                    _logger.LogInformation(
                        "✓ Updated relay {RelayId} ConnectedNodeIds: added {NodeId}, CurrentLoad={Load}",
                        relayNode.Id, cgnatNode.Id, relayNode.RelayInfo.CurrentLoad);
                }

                return true;
            }
            else
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                _logger.LogWarning(
                    "Failed to register peer for node {NodeId} on relay {RelayId}: {Error}",
                    cgnatNode.Id, relayNode.Id, error);
                return false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Error ensuring peer registration for node {NodeId} on relay {RelayId}",
                cgnatNode.Id, relayNode.Id);
            return false;
        }
    }
}