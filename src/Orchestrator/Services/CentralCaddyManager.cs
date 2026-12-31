using Orchestrator.Persistence;
using Microsoft.Extensions.Options;
using Orchestrator.Models;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Orchestrator.Services;

/// <summary>
/// Manages Caddy on the Orchestrator for central wildcard ingress.
/// Handles dynamic routing of *.{baseDomain} to appropriate nodes/VMs.
/// </summary>
public interface ICentralCaddyManager
{
    Task<bool> IsHealthyAsync(CancellationToken ct = default);
    Task<bool> InitializeWildcardConfigAsync(CancellationToken ct = default);

    [Obsolete("Use UpsertVmRouteAsync (Step 0 surgical update). Remove in next release.")]
    Task<bool> UpsertRouteAsync(CentralIngressRoute route, CancellationToken ct = default);

    [Obsolete("Use RemoveVmRouteAsync (Step 0 surgical update). Remove in next release.")]
    Task<bool> RemoveRouteAsync(string subdomain, CancellationToken ct = default);

    Task<bool> ReloadAllRoutesAsync(
        IEnumerable<CentralIngressRoute> routes,
        IEnumerable<CustomDomain>? customDomains = null,
        CancellationToken ct = default);

    Task<string?> GetWildcardCertStatusAsync(CancellationToken ct = default);

    void EnsureOrchestratorRoute(string domain, string upstream);

    // ─── Step 0 surgical operations (INGRESS_DESIGN.md §8.1) ─────────────
    Task<bool> UpsertVmRouteAsync(CentralIngressRoute route, CancellationToken ct = default);
    Task<bool> RemoveVmRouteAsync(string vmId, CancellationToken ct = default);
    Task<bool> UpsertCustomDomainRouteAsync(
        CustomDomain customDomain, CentralIngressRoute vmRoute, CancellationToken ct = default);
    Task<bool> RemoveCustomDomainRouteAsync(string customDomainId, CancellationToken ct = default);
}

public class CentralCaddyManager : ICentralCaddyManager
{
    private readonly HttpClient _httpClient;
    private readonly CentralIngressOptions _options;
    private readonly ILogger<CentralCaddyManager> _logger;

    // Orchestrator upstream — set by EnsureOrchestratorRouteAsync, defaults to localhost:5050
    private string _orchestratorUpstream = "localhost:5050";

    /// <summary>
    /// The visitor's address, for X-Real-IP. Not {http.request.remote.host}: Caddy 2.10 leaves that
    /// empty on HTTPS when only HTTP/1.1 is on, as here. X-Forwarded-For is Caddy's own work:
    /// it always sends the address it sees and drops what the caller claims.
    /// </summary>
    private static readonly string[] ClientAddress = ["{http.vars.client_ip}"];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly NodeAgentKeys _agentKeys;
    private readonly DataStore _dataStore;

    public CentralCaddyManager(
        HttpClient httpClient,
        IOptions<CentralIngressOptions> options,
        ILogger<CentralCaddyManager> logger,
        NodeAgentKeys agentKeys,
        DataStore dataStore)
    {
        _agentKeys = agentKeys;
        _dataStore = dataStore;
        _httpClient = httpClient;
        _options = options.Value;
        _logger = logger;

        _httpClient.BaseAddress = new Uri(_options.CaddyAdminUrl);
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task<bool> IsHealthyAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync("/config/", ct);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Caddy health check failed");
            return false;
        }
    }

    public async Task<bool> InitializeWildcardConfigAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_options.BaseDomain))
        {
            _logger.LogWarning("Central ingress not configured - no base domain set");
            return false;
        }

        _logger.LogInformation("Initializing central ingress for *.{Domain}", _options.BaseDomain);

        var config = BuildBaseConfig();
        return await ApplyConfigAsync(config, ct);
    }

    public async Task<bool> UpsertRouteAsync(CentralIngressRoute route, CancellationToken ct = default)
    {
        try
        {
            _logger.LogInformation(
                "Adding route: {Subdomain} → {NodeIp} → {VmIp}:{Port}",
                route.Subdomain, route.NodePublicIp, route.VmPrivateIp, route.TargetPort);

            return true; // Actual update happens in ReloadAllRoutesAsync
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error upserting route for {Subdomain}", route.Subdomain);
            return false;
        }
    }

    public async Task<bool> RemoveRouteAsync(string subdomain, CancellationToken ct = default)
    {
        try
        {
            _logger.LogInformation("Removing route: {Subdomain}", subdomain);
            return true; // Actual update happens in ReloadAllRoutesAsync
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error removing route for {Subdomain}", subdomain);
            return false;
        }
    }

    public async Task<bool> ReloadAllRoutesAsync(IEnumerable<CentralIngressRoute> routes, IEnumerable<CustomDomain>? customDomains = null, CancellationToken ct = default)
    {
        try
        {
            var routeList = routes.Where(r => r.Status == CentralRouteStatus.Active).ToList();
            var domainList = customDomains?.Where(d => d.Status == CustomDomainStatus.Active).ToList()
                             ?? new List<CustomDomain>();
            _logger.LogInformation(
                "Reloading central ingress with {RouteCount} VM routes + {DomainCount} custom domains",
                routeList.Count, domainList.Count);

            var config = await BuildFullConfigWithPreservedRoutesAsync(routeList, domainList, ct);
            return await ApplyConfigAsync(config, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reloading routes");
            return false;
        }
    }

    public async Task<string?> GetWildcardCertStatusAsync(CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync("/pki/ca/local/certificates", ct);
            if (response.IsSuccessStatusCode)
            {
                return "valid";
            }
            return "pending";
        }
        catch
        {
            return "unknown";
        }
    }

    public void EnsureOrchestratorRoute(
        string domain,
        string upstream)
    {
        // Store the upstream so BuildOrchestratorRoute() uses it.
        // The route itself is now included in every ReloadAllRoutesAsync call,
        // so no one-shot POST is needed.
        _orchestratorUpstream = upstream;

        _logger.LogInformation(
            "Orchestrator route configured: {Domain} → {Upstream} (included in every config reload)",
            domain, upstream);
    }

    /// <summary>What Caddy did not like. It quotes a DNS token it can't use, which must not end up in the log.</summary>
    private async Task<string> ProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var problem = await response.Content.ReadAsStringAsync(ct);
        return string.IsNullOrEmpty(_options.DnsApiToken)
            ? problem
            : problem.Replace(_options.DnsApiToken, "(DNS token)");
    }

    private async Task<bool> ApplyConfigAsync(object config, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var response = await _httpClient.PostAsync("/load", content, ct);

            if (!response.IsSuccessStatusCode)
            {
                var error = await ProblemAsync(response, ct);
                _logger.LogError("Failed to apply Caddy config: {Status} - {Error}",
                    response.StatusCode, error);
                return false;
            }

            _logger.LogInformation("✓ Central Caddy configuration applied");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying Caddy config");
            return false;
        }
    }

    // =========================================================================
    // Surgical route operations (Step 0 — INGRESS_DESIGN.md §8.1)
    //
    // Each VM and custom-domain route carries a stable @id (see BuildRouteConfig).
    // Lifecycle events use these methods instead of full-config rebuilds.
    //
    // Order invariant maintained: orchestrator-route at index 0, vm-catchall last,
    // everything else inserted between (order irrelevant — all specific FQDNs).
    // =========================================================================

    private const string RoutesBasePath = "/config/apps/http/servers/central_ingress/routes";

    /// <summary>
    /// Insert or replace a route by @id. Tries PATCH first (replace existing);
    /// on 404 inserts it before the catch-all.
    ///
    /// Used by AddVmRouteAsync, UpdateVmRouteAsync, AddCustomDomainRouteAsync —
    /// callers don't need to know whether the route already exists.
    /// </summary>
    private async Task<bool> UpsertRouteByIdAsync(
        string atId, object routeConfig, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(routeConfig, JsonOptions);

        // PATCH replaces. PUT would insert a second route with this id next to the first one,
        // so the address of a VM that moved could still lead to its old node.
        using (var patchContent = new StringContent(json, Encoding.UTF8, "application/json"))
        {
            var patchResp = await _httpClient.PatchAsync($"/id/{atId}", patchContent, ct);
            if (patchResp.IsSuccessStatusCode)
            {
                _logger.LogInformation("✓ Route updated: {AtId}", atId);
                return true;
            }

            if (patchResp.StatusCode != System.Net.HttpStatusCode.NotFound)
            {
                var err = await ProblemAsync(patchResp, ct);
                _logger.LogError("Caddy PATCH /id/{AtId} failed: {Status} {Error}",
                    atId, patchResp.StatusCode, err);
                return false;
            }
        }

        // 404 — route does not exist. Insert it BEFORE the catch-all.
        //
        // Caddy admin API semantics (https://caddyserver.com/docs/api):
        //   POST /config/[path]   — appends to array (ignores any numeric index)
        //   PUT  /config/[path]/N — inserts into array at index N (shifts the
        //                           element at N and everything after it down)
        //
        // POST /id/<id> appends — it does NOT insert-before, as the previous
        // version of this method assumed. The 200 OK we got back masked the
        // fact that the route was being added at the end (after vm-catchall).
        //
        // Correct approach: find the catch-all's current index, then PUT at
        // that index. We anchor on identity (the @id) and resolve to position
        // at call time, so the operation is robust against reload reordering.
        //
        // Cold-boot fallback: if vm-catchall is not present yet (the very
        // first surgical insert before any full reload has run), append. The
        // next full reload re-establishes canonical order.

        var catchallIndex = await FindRouteIndexByIdAsync("vm-catchall", ct);

        if (catchallIndex >= 0)
        {
            using var putBeforeContent = new StringContent(json, Encoding.UTF8, "application/json");
            var putBeforeResp = await _httpClient.PutAsync(
                $"{RoutesBasePath}/{catchallIndex}", putBeforeContent, ct);
            if (putBeforeResp.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "✓ Route inserted at index {Index} (before vm-catchall): {AtId}",
                    catchallIndex, atId);
                return true;
            }

            var err = await ProblemAsync(putBeforeResp, ct);
            _logger.LogError("Caddy PUT {Path}/{Index} (for {AtId}) failed: {Status} {Error}",
                RoutesBasePath, catchallIndex, atId, putBeforeResp.StatusCode, err);
            return false;
        }

        // vm-catchall not present yet — append. Next full reload corrects order.
        using (var appendContent = new StringContent(json, Encoding.UTF8, "application/json"))
        {
            var appendResp = await _httpClient.PostAsync(RoutesBasePath, appendContent, ct);
            if (appendResp.IsSuccessStatusCode)
            {
                _logger.LogInformation("✓ Route appended (vm-catchall absent): {AtId}", atId);
                return true;
            }

            var appendErr = await ProblemAsync(appendResp, ct);
            _logger.LogError("Caddy POST {Path} (for {AtId}, append fallback) failed: {Status} {Error}",
                RoutesBasePath, atId, appendResp.StatusCode, appendErr);
            return false;
        }
    }

    /// <summary>
    /// Find the array index of a route by its @id. Returns -1 if absent or on error.
    /// Used by UpsertRouteByIdAsync to anchor insert-before operations on the
    /// catch-all's identity rather than a hard-coded index that drifts with reloads.
    /// </summary>
    private async Task<int> FindRouteIndexByIdAsync(string atId, CancellationToken ct)
    {
        try
        {
            var resp = await _httpClient.GetAsync(RoutesBasePath, ct);
            if (!resp.IsSuccessStatusCode) return -1;

            var json = await resp.Content.ReadAsStringAsync(ct);
            var routes = JsonSerializer.Deserialize<JsonElement>(json);
            if (routes.ValueKind != JsonValueKind.Array) return -1;

            int i = 0;
            foreach (var route in routes.EnumerateArray())
            {
                if (route.TryGetProperty("@id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.String &&
                    idProp.GetString() == atId)
                {
                    return i;
                }
                i++;
            }
            return -1;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FindRouteIndexByIdAsync failed for {AtId}", atId);
            return -1;
        }
    }

    /// <summary>
    /// Remove a route by @id. 404 is treated as success — the route was already absent.
    /// </summary>
    private async Task<bool> RemoveRouteByIdAsync(string atId, CancellationToken ct)
    {
        try
        {
            var resp = await _httpClient.DeleteAsync($"/id/{atId}", ct);
            if (resp.IsSuccessStatusCode)
            {
                _logger.LogInformation("✓ Route removed: {AtId}", atId);
                return true;
            }

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _logger.LogDebug("Route {AtId} already absent — no-op", atId);
                return true;
            }

            var err = await ProblemAsync(resp, ct);
            _logger.LogError("Caddy DELETE /id/{AtId} failed: {Status} {Error}",
                atId, resp.StatusCode, err);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error removing route {AtId}", atId);
            return false;
        }
    }

    // ─── Public surgical API ─────────────────────────────────────────────────

    public async Task<bool> UpsertVmRouteAsync(CentralIngressRoute route, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(route.NodePublicIp))
        {
            _logger.LogWarning("Skipping route upsert for VM {VmId}: no NodePublicIp", route.VmId);
            return false;
        }

        var atId = $"vm-{route.VmId}";
        return await UpsertRouteByIdAsync(atId, BuildRouteConfig(route, Upstream(route, await _dataStore.GetNodeAsync(route.NodeId), route.VmId, route.TargetPort)), ct);
    }

    public Task<bool> RemoveVmRouteAsync(string vmId, CancellationToken ct = default)
    {
        return RemoveRouteByIdAsync($"vm-{vmId}", ct);
    }

    public async Task<bool> UpsertCustomDomainRouteAsync(
        CustomDomain customDomain, CentralIngressRoute vmRoute, CancellationToken ct = default)
    {
        var atId = $"cd-{customDomain.Id}";
        return await UpsertRouteByIdAsync(
            atId, BuildCustomDomainRouteConfig(customDomain, vmRoute, Upstream(vmRoute, await _dataStore.GetNodeAsync(vmRoute.NodeId), customDomain.VmId, customDomain.TargetPort)), ct);
    }

    public Task<bool> RemoveCustomDomainRouteAsync(string customDomainId, CancellationToken ct = default)
    {
        return RemoveRouteByIdAsync($"cd-{customDomainId}", ct);
    }

    /// <summary>
    /// Build full config while preserving non-VM routes (infrastructure routes)
    /// </summary>
    private async Task<object> BuildFullConfigWithPreservedRoutesAsync(
        List<CentralIngressRoute> vmRoutes,
        List<CustomDomain> customDomains,
        CancellationToken ct)
    {
        // Get current configuration from Caddy
        var existingRoutes = await GetExistingNonVmRoutesAsync(ct);

        // Build VM subdomain routes
        // VmPrivateIp is metadata only — BuildRouteConfig routes to NodePublicIp:5100
        // and rewrites to /api/vms/{vmId}/proxy/http/{port}. Filtering on VmPrivateIp
        // silently drops migrated VMs whose private IP hasn't been updated on the new node.
        var nodes = new Dictionary<string, Node?>();
        foreach (var nodeId in vmRoutes.Select(r => r.NodeId).Distinct())
            nodes[nodeId] = await _dataStore.GetNodeAsync(nodeId);

        var caddyVmRoutes = vmRoutes
            .Where(r => !string.IsNullOrEmpty(r.NodePublicIp))
            .Select(r => BuildRouteConfig(r, Upstream(r, nodes[r.NodeId], r.VmId, r.TargetPort)))
            .ToList();

        // Build custom domain routes — each custom domain maps to a VM's existing route info
        var vmRouteLookup = vmRoutes.ToDictionary(r => r.VmId, r => r);
        foreach (var cd in customDomains)
        {
            if (vmRouteLookup.TryGetValue(cd.VmId, out var vmRoute))
            {
                caddyVmRoutes.Add(BuildCustomDomainRouteConfig(cd, vmRoute, Upstream(vmRoute, nodes[vmRoute.NodeId], cd.VmId, cd.TargetPort)));
            }
        }

        // Add catch-all for unmatched VM subdomains
        caddyVmRoutes.Add(BuildCatchAllRoute());

        // Build the final route list:
        // 1. Orchestrator domain route (highest priority — always first)
        // 2. Preserved infrastructure routes (excluding orchestrator — we rebuild it)
        // 3. VM subdomain routes + custom domain routes + catch-all
        var allRoutes = new List<object>();

        // Always include orchestrator route if configured
        var orchRoute = BuildOrchestratorRoute();
        if (orchRoute != null)
        {
            allRoutes.Add(orchRoute);
        }

        // Filter orchestrator domain out of preserved routes to avoid duplication
        var orchDomain = _options.OrchestratorDomain;
        foreach (var preserved in existingRoutes)
        {
            // Skip if this is the orchestrator route (we already added it above)
            if (!string.IsNullOrEmpty(orchDomain))
            {
                var json = JsonSerializer.Serialize(preserved, JsonOptions);
                if (json.Contains(orchDomain, StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            allRoutes.Add(preserved);
        }

        allRoutes.AddRange(caddyVmRoutes);

        _logger.LogInformation(
            "Combined routes: {InfraRoutes} infrastructure + {VmRoutes} VM + {CustomDomains} custom = {Total} total",
            existingRoutes.Count, vmRoutes.Count, customDomains.Count, allRoutes.Count);

        return new
        {
            admin = new { listen = "localhost:2019" },
            logging = new
            {
                logs = new
                {
                    @default = new
                    {
                        writer = new
                        {
                            output = "file",
                            filename = "/var/log/caddy/central-ingress.log"
                        },
                        // A failed request is logged with its address. These two let their
                        // bearer into a terminal, files or the image of a VM.
                        encoder = new
                        {
                            format = "filter",
                            wrap = new { format = "json" },
                            fields = new Dictionary<string, object>
                            {
                                ["request>uri"] = new
                                {
                                    filter = "query",
                                    actions = new[]
                                    {
                                        new { type = "delete", parameter = "token" },
                                        new { type = "delete", parameter = VmExportLinks.Parameter },
                                    }
                                }
                            }
                        }
                    }
                }
            },
            apps = new
            {
                http = new
                {
                    servers = new
                    {
                        central_ingress = new
                        {
                            listen = new[] { ":80", ":443" },
                            routes = allRoutes,
                            protocols = new[] { "h1" },
                            automatic_https = new { disable = false, disable_redirects = false }
                        }
                    }
                },
                tls = BuildTlsConfig(customDomains.Any())
            }
        };
    }

    /// <summary>
    /// Get existing routes that are NOT VM routes (preserve infrastructure)
    /// </summary>
    private async Task<List<object>> GetExistingNonVmRoutesAsync(CancellationToken ct)
    {
        try
        {
            var response = await _httpClient.GetAsync(
                "/config/apps/http/servers/central_ingress/routes", ct);

            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Could not fetch existing routes, starting fresh");
                return new List<object>();
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            var routes = JsonSerializer.Deserialize<JsonElement>(json);

            if (routes.ValueKind != JsonValueKind.Array)
            {
                return new List<object>();
            }

            var preservedRoutes = new List<object>();
            var vmDomainPattern = $".{_options.BaseDomain}"; // Match *.vms.stackfi.tech

            foreach (var route in routes.EnumerateArray())
            {
                // Check if this is a VM route (contains our VM domain pattern or VM proxy rewrite)
                var isVmRoute = false;

                if (route.TryGetProperty("match", out var matchArray) && matchArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var match in matchArray.EnumerateArray())
                    {
                        if (match.TryGetProperty("host", out var hostArray) && hostArray.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var host in hostArray.EnumerateArray())
                            {
                                var hostStr = host.GetString() ?? "";
                                // Check if this host matches VM pattern or wildcard
                                if (hostStr.Contains(vmDomainPattern) || hostStr.StartsWith("*."))
                                {
                                    isVmRoute = true;
                                    break;
                                }
                            }
                        }
                        if (isVmRoute) break;
                    }
                }

                // Also check if route has a rewrite handler targeting VM proxy (custom domain routes)
                if (!isVmRoute && route.TryGetProperty("handle", out var handleArray) &&
                    handleArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var handler in handleArray.EnumerateArray())
                    {
                        if (handler.TryGetProperty("handler", out var handlerName) &&
                            handlerName.GetString() == "rewrite" &&
                            handler.TryGetProperty("uri", out var uriProp))
                        {
                            var uri = uriProp.GetString() ?? "";
                            if (uri.Contains("/api/vms/") && uri.Contains("/proxy/http/"))
                            {
                                isVmRoute = true;
                                break;
                            }
                        }
                    }
                }

                // Preserve non-VM routes (infrastructure routes)
                if (!isVmRoute)
                {
                    // Convert JsonElement back to object for serialization
                    var routeObj = JsonSerializer.Deserialize<object>(route.GetRawText(), JsonOptions);
                    if (routeObj != null)
                    {
                        preservedRoutes.Add(routeObj);

                        // Log what we're preserving
                        if (route.TryGetProperty("match", out var m) &&
                            m.ValueKind == JsonValueKind.Array &&
                            m.EnumerateArray().FirstOrDefault().TryGetProperty("host", out var h) &&
                            h.ValueKind == JsonValueKind.Array)
                        {
                            var hosts = string.Join(", ", h.EnumerateArray().Select(x => x.GetString()));
                            _logger.LogInformation("Preserving infrastructure route: {Hosts}", hosts);
                        }
                    }
                }
            }

            return preservedRoutes;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error fetching existing routes, starting fresh");
            return new List<object>();
        }
    }

    /// <summary>
    /// Build base Caddy configuration with wildcard TLS
    /// </summary>
    private object BuildBaseConfig()
    {
        return new
        {
            admin = new { listen = "localhost:2019" },
            apps = new
            {
                http = new
                {
                    servers = new
                    {
                        central_ingress = new
                        {
                            listen = new[] { ":80", ":443" },
                            routes = new object[] { },
                            protocols = new[] { "h1" },  // Force HTTP/1.1 only (fixes code-server and other WebSocket services)
                            automatic_https = new
                            {
                                disable = false,
                                disable_redirects = false
                            }
                        }
                    }
                },
                tls = BuildTlsConfig()
            }
        };
    }

    /// <summary>
    /// Build route configuration for a single VM
    /// </summary>
    private object BuildRouteConfig(CentralIngressRoute route, AgentUpstream upstream)
    {
        var subdomain = route.Subdomain.EndsWith($".{_options.BaseDomain}")
            ? route.Subdomain
            : $"{route.Subdomain}.{_options.BaseDomain}";

        return new Dictionary<string, object>
        {
            ["@id"] = $"vm-{route.VmId}",
            ["match"] = new[]
            {
            new { host = new[] { subdomain } }
        },
            ["handle"] = new object[]
            {
            new
            {
                handler = "rewrite",
                uri = $"/api/vms/{route.VmId}/proxy/http/{route.TargetPort}{{http.request.uri}}"
            },
            new
            {
                handler = "reverse_proxy",
                upstreams = new[]
                {
                    new { dial = upstream.Dial }
                },
                headers = new
                {
                    request = new
                    {
                        set = WithProof(upstream.Proof, new Dictionary<string, string[]>
                        {
                            ["Host"] = new[] { "{http.request.host}" },
                            ["X-Forwarded-Proto"] = new[] { "{http.request.scheme}" },
                            ["X-Forwarded-Host"] = new[] { "{http.request.host}" },
                            ["X-Real-IP"] = ClientAddress
                        }),
                        // A visitor never gets to say anything in the node key's header.
                        delete = new[] { NodeAgentKeys.Header }
                    }
                },
                transport = upstream.Transport,
                flush_interval = -1
            }
            },
            ["terminal"] = true
        };
    }

    /// <summary>
    /// Build route configuration for a custom domain pointing to a VM
    /// </summary>
    private object BuildCustomDomainRouteConfig(CustomDomain customDomain, CentralIngressRoute vmRoute, AgentUpstream upstream)
    {
        return new Dictionary<string, object>
        {
            ["@id"] = $"cd-{customDomain.Id}",
            ["match"] = new[]
            {
            new { host = new[] { customDomain.Domain } }
        },
            ["handle"] = new object[]
            {
            new
            {
                handler = "rewrite",
                uri = $"/api/vms/{customDomain.VmId}/proxy/http/{customDomain.TargetPort}{{http.request.uri}}"
            },
            new
            {
                handler = "reverse_proxy",
                upstreams = new[]
                {
                    new { dial = upstream.Dial }
                },
                headers = new
                {
                    request = new
                    {
                        set = WithProof(upstream.Proof, new Dictionary<string, string[]>
                        {
                            ["Host"] = new[] { "{http.request.host}" },
                            ["X-Forwarded-Proto"] = new[] { "{http.request.scheme}" },
                            ["X-Forwarded-Host"] = new[] { "{http.request.host}" },
                            ["X-Real-IP"] = ClientAddress
                        }),
                        // A visitor never gets to say anything in the node key's header.
                        delete = new[] { NodeAgentKeys.Header }
                    }
                },
                transport = upstream.Transport,
                flush_interval = -1
            }
            },
            ["terminal"] = true
        };
    }

    /// <summary>
    /// Build catch-all route for unmatched subdomains
    /// </summary>
    /// <summary>Where and how Caddy reaches the agent hosting a route's VM.</summary>
    /// <param name="Proof">What lets visitors' requests for this VM and port into the node.</param>
    private sealed record AgentUpstream(string Dial, Dictionary<string, object> Transport, string? Proof);

    /// <summary>
    /// The agent upstream for a route. A node that reported its HTTPS certificate
    /// is reached over HTTPS, and Caddy trusts exactly that certificate (it is its
    /// own CA here, so nothing else verifies). Older agents: plain HTTP on 5100.
    /// The routes are rebuilt when a node's certificate or key changes.
    /// </summary>
    private AgentUpstream Upstream(CentralIngressRoute route, Node? node, string vmId, int port)
    {
        var proof = _agentKeys.ForTenantTraffic(node, vmId, port);
        var transport = new Dictionary<string, object>
        {
            ["protocol"] = "http",
            ["read_buffer_size"] = 16384,
            ["versions"] = new[] { "1.1" },
            ["dial_timeout"] = "10s",
            ["response_header_timeout"] = "600s",
            ["read_timeout"] = "600s"
        };

        if (!NodeAgentTls.UsesTls(node))
            return new AgentUpstream($"{route.NodePublicIp}:5100", transport, proof);

        transport["tls"] = new Dictionary<string, object>
        {
            ["ca"] = new Dictionary<string, object>
            {
                ["provider"] = "inline",
                ["trusted_ca_certs"] = new[] { node!.AgentTlsCertificate! }
            },
            ["server_name"] = NodeAgentTls.ServerName
        };
        return new AgentUpstream($"{route.NodePublicIp}:{node.AgentTlsPort}", transport, proof);
    }

    /// <summary>
    /// Adds the proof for this VM and port to the headers Caddy sets on visitors' requests.
    /// The node's own key never travels with them: the node would take such a request for
    /// the orchestrator, wherever its path leads. The proof changes when the node registers
    /// again; registration reloads all routes.
    /// </summary>
    private static Dictionary<string, string[]> WithProof(string? proof, Dictionary<string, string[]> headers)
    {
        if (proof != null) headers[NodeAgentKeys.TenantHeader] = new[] { proof };
        return headers;
    }

    private object BuildCatchAllRoute()
    {
        return new Dictionary<string, object>
        {
            ["@id"] = "vm-catchall",
            ["match"] = new[]
            {
            new { host = new[] { $"*.{_options.BaseDomain}" } }
        },
            ["handle"] = new[]
            {
            new
            {
                handler = "static_response",
                status_code = 404,
                headers = new
                {
                    content_Type = new[] { "application/json" }
                },
                body = "{\"error\":\"VM not found\",\"message\":\"This subdomain is not associated with any running VM\",\"hint\":\"The VM may be stopped or the subdomain may be incorrect\"}"
            }
        },
            ["terminal"] = true
        };
    }

    /// <summary>
    /// Build the reverse-proxy route for the orchestrator's own domain.
    /// Included in every config reload so it can never be lost.
    /// </summary>
    private object? BuildOrchestratorRoute()
    {
        if (string.IsNullOrEmpty(_options.OrchestratorDomain))
            return null;

        return new Dictionary<string, object>
        {
            ["@id"] = "orchestrator-route",
            ["match"] = new[] { new { host = new[] { _options.OrchestratorDomain } } },
            ["handle"] = new object[]
            {
                new
                {
                    handler = "reverse_proxy",
                    upstreams = new[] { new { dial = _orchestratorUpstream } },
                    headers = new
                    {
                        request = new
                        {
                            set = new Dictionary<string, string[]>
                            {
                                ["X-Forwarded-Proto"] = new[] { "{http.request.scheme}" },
                                ["X-Real-IP"]         = ClientAddress
                            }
                        }
                    },
                    transport = new
                    {
                        protocol = "http",
                        read_timeout = "300s",
                        response_header_timeout = "300s"
                    }
                }
            },
            ["terminal"] = true
        };
    }

    /// <summary>
    /// Build TLS configuration for wildcard certificate + on-demand TLS for custom domains
    /// </summary>
    private object? BuildTlsConfig(bool hasCustomDomains = false)
    {
        if (string.IsNullOrEmpty(_options.AcmeEmail) || string.IsNullOrEmpty(_options.DnsApiToken))
        {
            _logger.LogWarning("ACME email or DNS token not configured - TLS may not work");
            return null;
        }

        var dnsChallenge = _options.DnsProvider.ToLower() switch
        {
            "cloudflare" => new
            {
                provider = new
                {
                    name = "cloudflare",
                    api_token = _options.DnsApiToken
                }
            },
            "route53" => new
            {
                provider = new
                {
                    name = "route53"
                }
            },
            "digitalocean" => new
            {
                provider = new
                {
                    name = "digitalocean",
                    api_token = _options.DnsApiToken
                }
            },
            _ => (object?)null
        };

        var acmeCa = _options.UseAcmeStaging
            ? "https://acme-staging-v02.api.letsencrypt.org/directory"
            : "https://acme-v02.api.letsencrypt.org/directory";

        // Wildcard policy for *.baseDomain using DNS-01 challenge
        var wildcardPolicy = new Dictionary<string, object>
        {
            ["subjects"] = string.IsNullOrEmpty(_options.OrchestratorDomain)
                ? new[] { $"*.{_options.BaseDomain}" }
                : new[] { $"*.{_options.BaseDomain}", _options.OrchestratorDomain },
            ["issuers"] = new object[]
            {
                new
                {
                    module = "acme",
                    ca = acmeCa,
                    email = _options.AcmeEmail,
                    challenges = new { dns = dnsChallenge }
                }
            }
        };

        var policies = new List<object> { wildcardPolicy };

        // On-demand TLS catch-all policy (no subjects) is ALWAYS present, not
        // gated on existing custom domains. The real gate is the domain-check
        // permission endpoint below, which 404s for any domain that is not an
        // Active custom domain — so Caddy will not issue a cert for it. Making
        // the policy unconditional removes a design seam: the surgical custom-
        // domain route path (UpsertCustomDomainRouteAsync) adds only the route,
        // never the TLS policy, so if the policy were gated on hasCustomDomains
        // a freshly verified domain on an otherwise-clean Caddy would have a
        // route but no way to obtain a cert (tlsv1 alert internal error).
        var onDemandPolicy = new Dictionary<string, object>
        {
            ["issuers"] = new object[]
            {
                new
                {
                    module = "acme",
                    ca = acmeCa,
                    email = _options.AcmeEmail,
                }
            },
            ["on_demand"] = true
        };
        policies.Add(onDemandPolicy);

        var automation = new Dictionary<string, object>
        {
            ["policies"] = policies
        };

        // on_demand lives inside automation (not a sibling of it).
        // Uses tls.permission.http module — "ask" was deprecated in Caddy 2.10.
        // The permission endpoint is the gate: it returns 200 only for Active
        // custom domains, 404 otherwise, so Caddy never issues unwanted certs.
        automation["on_demand"] = new Dictionary<string, object>
        {
            ["permission"] = new Dictionary<string, object>
            {
                ["module"] = "http",
                ["endpoint"] = "http://localhost:5050/api/central-ingress/domain-check"
            }
        };

        return new { automation };
    }
}