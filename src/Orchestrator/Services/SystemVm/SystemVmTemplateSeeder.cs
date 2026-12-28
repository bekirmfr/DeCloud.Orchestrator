using DeCloud.Orchestrator.Services;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Models;
using Orchestrator.Persistence;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Orchestrator.Services.SystemVm;

/// <summary>
/// Seeds system VM templates (relay, dht, blockstore) into MongoDB at startup.
///
/// Uses the same unified artifact pipeline as community templates:
///   - Compiled binaries → HTTPS artifact (hosted on GitHub Releases in DeCloud.Builds)
///   - Scripts, dashboards, images → inline data: URI artifact (stored in template document)
///   - Static config (systemd units, nginx, env files) → embedded in CloudInitTemplate
///
/// UPDATING TEMPLATES
/// When any script or asset changes in DeCloud.Builds:
///   1. cd DeCloud.Builds
///   2. bash compute-artifact-constants.sh
///   3. Copy the updated constants for changed artifacts into this file
///   4. Bump the affected TemplateRevision constant (e.g., DhtTemplateRevision)
///   5. Commit to the Orchestrator repo
///
/// When a new binary release is cut:
///   1. Update BinaryReleaseTag, the HTTPS URLs, and the SHA256 constants
///   2. Bump the affected TemplateRevision constant
///   3. Commit
///
/// On next orchestrator startup, SeedAsync detects the higher revision and
/// updates MongoDB. Nodes pick up the new template on next registration
/// via the P9 systemTemplatesPending channel.
/// </summary>
public sealed partial class SystemVmTemplateSeeder
{
    // ── Binary release (HTTPS artifacts) ────────────────────────────────
    // Update these when a new binary release is cut in DeCloud.Builds.

    /// <summary>
    /// The only constant to update when cutting a new binary release.
    /// Everything else — SHA256, size, URL — is resolved from the
    /// cosign-verified manifest at seed time.
    /// </summary>
    private const string BinaryReleaseTag = "binaries/v1.5.2";

    // ── Inline artifact constants (data: URIs) ───────────────────────────
    // Supplied by the partial class in Services/TemplateConstants/
    // SystemVmTemplateSeeder.Artifacts.cs (auto-generated, do not edit).
    //
    // To regenerate after editing a script in DeCloud.Builds:
    //   cd DeCloud.Builds/system-vms
    //   bash compute-artifact-constants.sh
    //   (auto-copies to Services/TemplateConstants/)
    //   Bump the affected TemplateRevision constant below.

    // ── Infrastructure ───────────────────────────────────────────────────

    private readonly DataStore _dataStore;
    private readonly BinaryReleaseResolver _releaseResolver;
    private readonly ILogger<SystemVmTemplateSeeder> _logger;

    public SystemVmTemplateSeeder(
        DataStore dataStore,
        BinaryReleaseResolver releaseResolver,
        ILogger<SystemVmTemplateSeeder> logger)
    {
        _dataStore = dataStore;
        _releaseResolver = releaseResolver;
        _logger = logger;
    }

    // ── Entry point ──────────────────────────────────────────────────────

    /// <summary>
    /// Seed all three system VM templates. Called from TemplateSeederService.SeedAsync.
    /// Idempotent: skips if the stored revision is already current; replaces if lower.
    /// </summary>
    public async Task SeedAsync(CancellationToken ct = default)
    {
        // Resolve binary artifact metadata from the cosign-verified release manifest.
        // Called once per seed; cached in memory for the process lifetime.
        var binaries = await _releaseResolver.ResolveAsync(BinaryReleaseTag, ct);

        await SeedTemplateAsync(BuildRelayTemplate(binaries), ct);
        await SeedTemplateAsync(BuildDhtTemplate(binaries), ct);
        await SeedTemplateAsync(BuildBlockstoreTemplate(binaries), ct);
    }

    // ── Template builders ─────────────────────────────────────────────────

    /// <summary>
    /// Everything the DHT VM is told. Its image (see <see cref="DhtVmSpec"/>) has no
    /// cloud-init: it reads the lines under decloud_env, fetches the program, checks
    /// it, and runs it with the other lines as its environment. The program does the
    /// rest (DECLOUD_STANDALONE): private network, finding peers, dashboard.
    /// The first line is needed because the node agent handles this as cloud-init.
    /// </summary>
    private const string DhtSettings = """
        #cloud-config
        decloud_env: |
          PROGRAM_URL=${ARTIFACT_URL:dht-node}
          PROGRAM_SHA256=${ARTIFACT_SHA256:dht-node}
          DECLOUD_STANDALONE=1
          DECLOUD_NODE_ID=__NODE_ID__
          DECLOUD_VM_ID=__VM_ID__
          DECLOUD_VM_NAME=__VM_NAME__
          DECLOUD_REGION=__DHT_REGION__
          ORCHESTRATOR_URL=__ORCHESTRATOR_URL__
          DHT_LISTEN_PORT=4001
          DHT_API_PORT=5080
          DHT_DATA_DIR=/var/lib/decloud-dht
          GOMEMLIMIT=64MiB

        """;

    private static VmTemplate BuildDhtTemplate(BinaryManifest binaries)
    {
        var amd64 = binaries.GetArtifact("dht-node-amd64");
        var arm64 = binaries.GetArtifact("dht-node-arm64");

        return new VmTemplate
        {
            Slug = "system-dht",
            Name = "DHT Peer Node",
            Description = "libp2p Kademlia DHT node for peer discovery, key-value storage, and GossipSub event propagation.",
            Version = "1.0.0",
            // Revision is derived from content hash in SeedTemplateAsync.
            Category = "infrastructure",
            AuthorId = "system",
            IsCommunity = false,
            IsVerified = true,
            Status = TemplateStatus.Published,
            Visibility = TemplateVisibility.Public,
            PricingModel = TemplatePricingModel.Free,
            CloudInitTemplate = DhtSettings,
            Variables = BuildDhtVariables(),
            Artifacts = new List<TemplateArtifact>
            {
                // ── Binary (HTTPS — DeCloud.Builds release) ──────────────────
                TemplateArtifact.Artifact("dht-node", "DHT node binary (libp2p Kademlia)",
                    ArtifactType.Binary, arch: "amd64",
                    sha256: amd64.Sha256, sizeBytes: amd64.SizeBytes,
                    sourceUrl: amd64.Url),

                TemplateArtifact.Artifact("dht-node", "DHT node binary — ARM64",
                    ArtifactType.Binary, arch: "arm64",
                    sha256: arm64.Sha256, sizeBytes: arm64.SizeBytes,
                    sourceUrl: arm64.Url),
            },
            ExposedPorts = new List<TemplatePort>
            {
                new() { Port = 5080, Protocol = "http", Description = "DHT API",
                    ReadinessCheck = new ServiceCheck { Strategy = CheckStrategy.HttpGet, HttpPath = "/health", LivenessCheck = true, TimeoutSeconds = 300 } },
                new() { Port = 5080, Protocol = "http", Description = "DHT mesh health",
                    ReadinessCheck = new ServiceCheck { Strategy = CheckStrategy.HttpGet, HttpPath = "/health/mesh", TimeoutSeconds = 600 } },
                new() { Port = 4001, Protocol = "tcp", Description = "DHT libp2p", IsPublic = true },
            },
            RecommendedSpec = new VmSpec
            {
                VirtualCpuCores = 1,
                MemoryBytes = DhtVmSpec.Standard.MemoryBytes,
                DiskBytes = 2L * 1024 * 1024 * 1024,
                QualityTier = QualityTier.Burstable,
                ComputePointCost = 1,
                ImageId = DhtVmSpec.Standard.ImageId,
            },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        }

    /// <summary>
    /// Everything the BlockStore VM is told, in the same way as the DHT VM
    /// (<see cref="DhtSettings"/>). BLOCKSTORE_DISK_DIR puts the blocks on the data
    /// disk, which the node keeps when it replaces the VM. The identity, the token
    /// and the storage share come from the node agent.
    /// </summary>
    private const string BlockStoreSettings = """
        #cloud-config
        decloud_env: |
          PROGRAM_URL=${ARTIFACT_URL:blockstore-node}
          PROGRAM_SHA256=${ARTIFACT_SHA256:blockstore-node}
          DECLOUD_STANDALONE=1
          DECLOUD_VM_NAME=__VM_NAME__
          DECLOUD_REGION=__BLOCKSTORE_REGION__
          BLOCKSTORE_NODE_ID=__NODE_ID__
          BLOCKSTORE_VM_ID=__VM_ID__
          ORCHESTRATOR_URL=__ORCHESTRATOR_URL__
          BLOCKSTORE_LISTEN_PORT=5001
          BLOCKSTORE_API_PORT=5090
          BLOCKSTORE_DISK_DIR=/var/lib/decloud-blockstore
          GOMEMLIMIT=96MiB

        """;

    private static VmTemplate BuildBlockstoreTemplate(BinaryManifest binaries)
    {
        var amd64 = binaries.GetArtifact("blockstore-node-amd64");
        var arm64 = binaries.GetArtifact("blockstore-node-arm64");

        return new VmTemplate
        {
            Slug = "system-blockstore",
            Name = "Block Store Node",
            Description = "libp2p BitSwap block store for content-addressed storage and data replication.",
            Version = "1.0.0",
            // Revision is derived from content hash in SeedTemplateAsync.
            Category = "infrastructure",
            AuthorId = "system",
            IsCommunity = false,
            IsVerified = true,
            Status = TemplateStatus.Published,
            Visibility = TemplateVisibility.Public,
            PricingModel = TemplatePricingModel.Free,
            CloudInitTemplate = BlockStoreSettings,
            Variables = BuildBlockStoreVariables(),
            Artifacts = new List<TemplateArtifact>
            {
                // ── Binary (HTTPS — DeCloud.Builds release) ──────────────────
                TemplateArtifact.Artifact("blockstore-node", "BlockStore node binary",
                    ArtifactType.Binary, arch: "amd64",
                    sha256: amd64.Sha256, sizeBytes: amd64.SizeBytes,
                    sourceUrl: amd64.Url),

                TemplateArtifact.Artifact("blockstore-node", "BlockStore node binary — ARM64",
                    ArtifactType.Binary, arch: "arm64",
                    sha256: arm64.Sha256, sizeBytes: arm64.SizeBytes,
                    sourceUrl: arm64.Url),
            },

            ExposedPorts = new List<TemplatePort>
            {
                new() { Port = 5090,
                    Protocol = "http",
                    Description = "BlockStore API",
                    ReadinessCheck = new ServiceCheck {
                        Strategy = CheckStrategy.HttpGet,
                        HttpPath = "/health",
                        LivenessCheck = true,
                        TimeoutSeconds = 300 } },
                new() { Port = 5090,
                    Protocol = "http",
                    Description = "BlockStore mesh health",
                    ReadinessCheck = new ServiceCheck {
                        Strategy = CheckStrategy.HttpGet,
                        HttpPath = "/health/mesh",
                        TimeoutSeconds = 600 } },
                new() { Port = 5001,
                    Protocol = "tcp",
                    Description = "BlockStore bitswap",
                    IsPublic = true },
            },

            RecommendedSpec = new VmSpec
            {
                VirtualCpuCores = 1,
                MemoryBytes = BlockStoreVmSpec.Standard.MemoryBytes,
                DiskBytes = 2L * 1024 * 1024 * 1024,
                QualityTier = QualityTier.Burstable,
                ComputePointCost = 1,
                ImageId = BlockStoreVmSpec.Standard.ImageId,
            },

            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Everything the relay VM is told, in the same way as the DHT VM
    /// (<see cref="DhtSettings"/>). Its WireGuard key, API token and subnet are not
    /// here: the program asks the node agent for them, so they are not on the
    /// settings CD.
    /// </summary>
    private const string RelaySettings = """
        #cloud-config
        decloud_env: |
          PROGRAM_URL=${ARTIFACT_URL:relay-node}
          PROGRAM_SHA256=${ARTIFACT_SHA256:relay-node}
          DECLOUD_NODE_ID=__NODE_ID__
          DECLOUD_VM_ID=__VM_ID__
          DECLOUD_VM_NAME=__VM_NAME__
          DECLOUD_REGION=__RELAY_REGION__
          RELAY_CAPACITY=__RELAY_CAPACITY__
          RELAY_PUBLIC_IP=__PUBLIC_IP__
          RELAY_DATA_DIR=/var/lib/decloud-relay
          HOST_MACHINE_ID=__HOST_MACHINE_ID__
          ORCHESTRATOR_URL=__ORCHESTRATOR_URL__
          ORCHESTRATOR_IP=__ORCHESTRATOR_IP__
          ORCHESTRATOR_PORT=__ORCHESTRATOR_PORT__
          ORCHESTRATOR_PUBLIC_KEY=__ORCHESTRATOR_PUBLIC_KEY__
          GOMEMLIMIT=64MiB

        """;

    private static VmTemplate BuildRelayTemplate(BinaryManifest binaries)
    {
        var amd64 = binaries.GetArtifact("relay-node-amd64");
        var arm64 = binaries.GetArtifact("relay-node-arm64");

        return new VmTemplate
        {
            Slug = "system-relay",
            Name = "Relay Node",
            Description = "WireGuard relay for CGNAT traversal and peer-to-peer overlay routing.",
            Version = "1.0.0",
            // Revision is derived from content hash in SeedTemplateAsync.
            Category = "infrastructure",
            AuthorId = "system",
            IsCommunity = false,
            IsVerified = true,
            Status = TemplateStatus.Published,
            Visibility = TemplateVisibility.Public,
            PricingModel = TemplatePricingModel.Free,
            CloudInitTemplate = RelaySettings,
            Variables = BuildRelayVariables(),
            Artifacts = new List<TemplateArtifact>
            {
                TemplateArtifact.Artifact("relay-node", "Relay program (WireGuard hub, API, dashboard)",
                    ArtifactType.Binary, arch: "amd64",
                    sha256: amd64.Sha256, sizeBytes: amd64.SizeBytes,
                    sourceUrl: amd64.Url),

                TemplateArtifact.Artifact("relay-node", "Relay program — ARM64",
                    ArtifactType.Binary, arch: "arm64",
                    sha256: arm64.Sha256, sizeBytes: arm64.SizeBytes,
                    sourceUrl: arm64.Url),
            },
            ExposedPorts = new List<TemplatePort>
            {
                new() { Port = 8080, Protocol = "http", Description = "Relay API",
                    ReadinessCheck = new ServiceCheck { Strategy = CheckStrategy.HttpGet, HttpPath = "/health", LivenessCheck = true, TimeoutSeconds = 300 } },
                new() { Port = 51820, Protocol = "udp", Description = "WireGuard", IsPublic = true },
            },
            RecommendedSpec = new VmSpec
            {
                VirtualCpuCores = 1,
                MemoryBytes = RelayVmSpec.Standard.MemoryBytes,
                DiskBytes = RelayVmSpec.Standard.DiskBytes,
                QualityTier = QualityTier.Burstable,
                ComputePointCost = 1,
                ImageId = RelayVmSpec.Standard.ImageId,
            },
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
    }

    // ── Seed helper ───────────────────────────────────────────────────────

    private async Task SeedTemplateAsync(VmTemplate template, CancellationToken ct)
    {
        var existing = await _dataStore.GetTemplateBySlugAsync(template.Slug);
        var newHash = ComputeContentHash(template);

        if (existing != null)
        {
            var existingHash = ComputeContentHash(existing);
            if (newHash == existingHash)
            {
                _logger.LogDebug(
                    "Template '{Slug}' content unchanged (hash {Hash}) — skipping",
                    template.Slug, newHash[..12]);
                return;
            }

            // Content changed. New revision must be strictly greater than existing.
            // Use Unix seconds — always increasing, always greater than any
            // previous manually-assigned revision (which topped out in the hundreds).
            var nextRevision = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (nextRevision <= existing.Revision)
                nextRevision = existing.Revision + 1; // safety: clock skew guard

            template.Revision = nextRevision;
            template.Id = existing.Id; // preserve MongoDB _id across updates

            _logger.LogInformation(
                "Template '{Slug}' content changed — updating r{OldRev} → r{NewRev} " +
                "(hash {OldHash} → {NewHash})",
                template.Slug, existing.Revision, template.Revision,
                ComputeContentHash(existing)[..12], newHash[..12]);
        }
        else
        {
            // First seed. Use Unix seconds as the initial revision.
            template.Revision = (int)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            _logger.LogInformation(
                "Seeding new template '{Slug}' r{Rev} (hash {Hash})",
                template.Slug, template.Revision, newHash[..12]);
        }

        await _dataStore.SaveTemplateAsync(template);
    }

    /// <summary>
    /// SHA256 of all deployment-affecting fields. Any change to cloud-init,
    /// variables, artifacts, version, resource spec or image produces a different
    /// hash, which triggers a revision bump in SeedTemplateAsync.
    ///
    /// Fields excluded: Revision (derived), Id (MongoDB), timestamps,
    /// display metadata (Name, Description, Category, ratings).
    /// </summary>
    private static string ComputeContentHash(VmTemplate template)
    {
        var content = new
        {
            template.Version,
            template.CloudInitTemplate,
            Variables = template.Variables
                .OrderBy(v => v.Name)
                .Select(v => new { v.Name, v.DefaultValue, v.Scope, v.Kind }),
            Artifacts = template.Artifacts
                .OrderBy(a => a.Name).ThenBy(a => a.Architecture)
                .Select(a => new { a.Name, a.Sha256, a.SourceUrl, a.SizeBytes, a.Type, a.Architecture }),
            template.DefaultEnvironmentVariables,
            // Resource spec included so changes to QualityTier or ComputePointCost
            // trigger a revision bump and node-side redeployment.
            // Resource specs included so changes to either trigger a revision
            // bump and node-side redeployment.
            MinimumSpec = template.MinimumSpec == null ? null : new
            {
                template.MinimumSpec.VirtualCpuCores,
                template.MinimumSpec.MemoryBytes,
                template.MinimumSpec.DiskBytes,
                template.MinimumSpec.QualityTier,
                template.MinimumSpec.ComputePointCost,
            },
            RecommendedSpec = template.RecommendedSpec == null ? null : new
            {
                template.RecommendedSpec.VirtualCpuCores,
                template.RecommendedSpec.MemoryBytes,
                template.RecommendedSpec.DiskBytes,
                template.RecommendedSpec.QualityTier,
                template.RecommendedSpec.ComputePointCost,
                // Without it, nodes keep the old image when only the image changes.
                template.RecommendedSpec.ImageId,
            },
        };

        var json = JsonSerializer.Serialize(content,
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// The placeholders in <see cref="DhtSettings"/>.
    /// </summary>
    private static List<TemplateVariable> BuildDhtVariables() => new()
    {
        new() { Name = "NODE_ID", Kind = VariableKind.Static, Required = true,
                Description = "Node unique identifier." },
        new() { Name = "VM_ID", Kind = VariableKind.Static, Required = true,
                Description = "VM unique identifier. Filled in by the node, which creates it." },
        new() { Name = "VM_NAME", Kind = VariableKind.Static, Required = true,
                Description = "VM display name, shown on the dashboard." },
        new() { Name = "DHT_REGION", Kind = VariableKind.Static, Required = false,
                DefaultValue = "default",
                Description = "Node region label. Resolver: DhtRegionResolver reads ctx.Node.Region." },
        new() { Name = "ORCHESTRATOR_URL", Kind = VariableKind.Static, Required = true,
                Description = "Where the program registers and asks for peers." },
    };

    /// <summary>
    /// The placeholders in <see cref="BlockStoreSettings"/>.
    /// </summary>
    private static List<TemplateVariable> BuildBlockStoreVariables() => new()
    {
        new() { Name = "NODE_ID", Kind = VariableKind.Static, Required = true,
                Description = "Node unique identifier." },
        new() { Name = "VM_ID", Kind = VariableKind.Static, Required = true,
                Description = "VM unique identifier. Filled in by the node, which creates it." },
        new() { Name = "VM_NAME", Kind = VariableKind.Static, Required = true,
                Description = "VM display name, shown on the dashboard." },
        new() { Name = "BLOCKSTORE_REGION", Kind = VariableKind.Static, Required = false,
                DefaultValue = "default",
                Description = "Node region label. Resolver: BlockStoreRegionResolver reads ctx.Node.Region." },
        new() { Name = "ORCHESTRATOR_URL", Kind = VariableKind.Static, Required = true,
                Description = "Where the program registers and asks for other stores." },
    };

    /// <summary>
    /// The placeholders in <see cref="RelaySettings"/>.
    /// </summary>
    private static List<TemplateVariable> BuildRelayVariables() => new()
    {
        new() { Name = "NODE_ID", Kind = VariableKind.Static, Required = true,
                Description = "Node unique identifier." },
        new() { Name = "VM_ID", Kind = VariableKind.Static, Required = true,
                Description = "VM unique identifier. Filled in by the node, which creates it." },
        new() { Name = "VM_NAME", Kind = VariableKind.Static, Required = true,
                Description = "VM display name, shown on the dashboard." },
        new() { Name = "RELAY_REGION", Kind = VariableKind.Static, Required = false,
                DefaultValue = "default",
                Description = "Node region label." },
        new() { Name = "RELAY_CAPACITY", Kind = VariableKind.Static, Required = false,
                DefaultValue = "10",
                Description = "Most nodes behind a carrier's NAT that this relay takes." },
        new() { Name = "PUBLIC_IP", Kind = VariableKind.Static, Required = true,
                Description = "Node public IP: the tunnel endpoint the relay reports to the orchestrator." },
        new() { Name = "HOST_MACHINE_ID", Kind = VariableKind.Static, Required = true,
                Description = "Host /etc/machine-id. Signs the message that asks the host to open port 51820." },
        new() { Name = "ORCHESTRATOR_URL", Kind = VariableKind.Static, Required = true,
                Description = "Where the relay registers." },
        new() { Name = "ORCHESTRATOR_IP", Kind = VariableKind.Static, Required = true,
                Description = "Address of the orchestrator's WireGuard endpoint. " +
                              "Derived from OrchestratorUrl; localhost substituted with node PublicIp." },
        new() { Name = "ORCHESTRATOR_PORT", Kind = VariableKind.Static, Required = false,
                DefaultValue = "51821",
                Description = "Port of the orchestrator's WireGuard endpoint." },
        new() { Name = "ORCHESTRATOR_PUBLIC_KEY", Kind = VariableKind.Static, Required = true,
                Description = "The orchestrator's WireGuard public key, a fixed peer of every relay." },
    };
}
