using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using MongoDB.Bson.Serialization.Attributes;
using Orchestrator.Models.Payment;
using Orchestrator.Services;
using System.Text.Json.Serialization;

namespace Orchestrator.Models;

/// <summary>
/// Represents a Virtual Machine in the network
/// </summary>
public class VirtualMachine
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = string.Empty;
    public VmCategory Category { get; set; } = VmCategory.Tenant;
    public VmRole Role { get; set; } = VmRole.General;

    /// <summary>
    /// Subdomain tier: Free (suffixed) or Premium (exact vanity name).
    /// All VMs start as Free. Premium is claimed via upgrade flow.
    /// </summary>
    public SubdomainTier SubdomainTier { get; set; } = SubdomainTier.Free;

    // Ownership
    public string? OwnerId { get; set; } = string.Empty;        // User/tenant ID
    public string? OwnerWallet
    {
        get => OwnerId;
        set => OwnerId = value;
    }

    // Placement
    public string NodeId { get; set; }                        // Which node it's running on
    public string? TargetNodeId { get; set; }                  // For migrations

    /// <summary>
    /// Source node of an in-flight migration. Set at dispatch in MigrateVmAsync
    /// when NodeId is optimistically advanced to the target; read on any
    /// migration-create failure (terminal ack, retryable ack, or timeout) to
    /// roll NodeId back to the source so the migration scan can re-evaluate.
    /// Cleared on successful migration and on rollback. Null when no migration
    /// is in flight.
    /// </summary>
    public string? MigrationSourceNodeId { get; set; }

    /// <summary>Set while the VM is being moved to another node on purpose.</summary>
    public VmMove? Move { get; set; }

    /// <summary>Set while the VM has private connections to others, or had some until just now.</summary>
    public VmLineEnd? Lines { get; set; }

    // Specification
    public VmSpec Spec { get; set; } = new();

    // State
    public VmStatus Status { get; set; } = VmStatus.Pending;
    /// <summary>
    /// The owner's standing intent for this VM's run-state. Written ONLY by
    /// intent-bearing transitions (see VmLifecycleManager.TransitionAsync):
    /// any arrival at Running stamps Running; Manual/Compliance stops stamp
    /// Stopped. Observation triggers (Heartbeat, NodeOffline, Timeout,
    /// CommandFailed) never touch it — that is the entire point: after a crash,
    /// Status says Stopped while DesiredStatus still says Running, and the
    /// TenantVmReconciler acts on exactly that gap.
    ///
    /// Null = legacy record predating this field. Unknown intent → the
    /// reconciler fails closed and skips. One explicit owner Start seeds it.
    /// </summary>
    public VmStatus? DesiredStatus { get; set; }
    public VmPowerState PowerState { get; set; } = VmPowerState.Off;
    public string? StatusMessage { get; set; }

    /// <summary>
    /// Administrative compliance hold. When true the VM is stopped and CANNOT be
    /// started or resumed by its owner — only an admin "resume-vm" lifts it.
    /// Orthogonal to Status/PowerState (which are driven by heartbeats and the
    /// lifecycle manager), so it survives state syncs. Default false.
    /// </summary>
    public bool ComplianceHold { get; set; }

    /// <summary>
    /// The abuse-report reference (ABU-YYYY-NNNNN) this hold was applied under,
    /// or null. Set and cleared together with ComplianceHold. This is the
    /// current-state answer to "what is this VM held for" — distinct from the
    /// append-only EnforcementAction audit row, which is the history. A targeted
    /// scan (Phase 6 pass 2b) is permitted only when the caller cites a reference
    /// that matches this field: the hold IS the "on cause" gate.
    /// Null on a hold applied before this field existed, and on any unheld VM.
    /// </summary>
    public string? ComplianceHoldReference { get; set; }

    // Timestamps
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? StoppedAt { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    /// <summary>
    /// When the current node confirmed it created this VM: the create ack's
    /// CompletedAt, in that node's clock. Reset on every create/migration ack.
    /// Heartbeat ghost detection compares it with the heartbeat's VmsListedAt
    /// (same clock) so a VM created after the node read its VM list is not
    /// mistaken for a VM that disappeared.
    /// </summary>
    public DateTime? NodeConfirmedAt { get; set; }
    /// <summary>
    /// When this VM's own node answered StartVm with NOT_FOUND: the node checked its
    /// memory, its database and libvirt and has no such VM. Restarting it there can
    /// never work, so auto-resume skips it; a replicated VM with a confirmed replica is
    /// rebuilt elsewhere by the migration scan (same pipeline as an offline node).
    /// Cleared when a create (migration) is confirmed on a node.
    /// </summary>
    public DateTime? NodeReportedMissingAt { get; set; }
    /// <summary>
    /// Last time this VM was reported in a node heartbeat.
    /// Owned exclusively by SyncVmStateFromHeartbeatAsync — stamped on every
    /// heartbeat cycle on the post-transition re-fetched object.
    /// Nullable: null until the first heartbeat is received, which prevents
    /// VMs that have never sent a heartbeat from appearing stale (DateTime.MinValue
    /// would cause LastHeartbeatAt-based checks to fire immediately).
    /// </summary>
    public DateTime? LastHeartbeatAt { get; set; }

    /// <summary>What it got when its owner last checked it from inside. Null: never.</summary>
    public VmCheck? LastCheck { get; set; }

    /// <summary>
    /// Set when this VM's placement constraints are no longer satisfied by
    /// its host node's locality — typically after the operator changes the
    /// node's country or region via re-registration.
    ///
    /// The migration scheduler treats NonCompliantSince != null as a trigger
    /// to relocate the VM to a compliant node, the same way it treats
    /// VmStatus.Error as a trigger for offline-node recovery.
    ///
    /// Cleared when the VM is successfully migrated to a compliant node, or
    /// when the node's locality is changed back to a compliant state.
    /// </summary>
    public DateTime? NonCompliantSince { get; set; }

    /// <summary>
    /// Human-readable explanation of why the VM is non-compliant.
    /// Set alongside NonCompliantSince by FlagNonCompliantVms.
    ///
    /// Examples:
    ///   "Constraint #0 failed: node.locality.jurisdictionTags contains EU — node country BR has tags [Mercosur]"
    ///   "Constraint #2 failed: node.locality.country in [DE, FR] — node is now BR"
    /// </summary>
    public string? NonComplianceReason { get; set; }

    /// <summary>
    /// Set while the VM runs on a node whose terms its owner hasn't accepted, because they are
    /// newer than the VM: from then on it is moved to another node. See VmMover.
    /// </summary>
    public DateTime? MoveForTermsAt { get; set; }

    // Networking
    public VmNetworkConfig NetworkConfig { get; set; } = new();

    /// <summary>
    /// Ingress configuration for this VM (auto-subdomain and custom domains)
    /// </summary>
    public VmIngressConfig? IngressConfig { get; set; }

    /// <summary>
    /// Direct access configuration (Smart Port Allocation for TCP/UDP)
    /// </summary>
    public VmDirectAccess? DirectAccess { get; set; }

    // Access
    public VmAccessInfo? AccessInfo { get; set; }
    
    // Billing
    public VmBillingInfo BillingInfo { get; set; } = new();
    
    // Runtime metrics (updated periodically)
    public VmMetrics? LatestMetrics { get; set; }
    
    // Tags/Labels
    public Dictionary<string, string> Labels { get; set; } = new();

    // =========================================================================
    // Template Tracking (for marketplace deployments)
    // =========================================================================
    
    /// <summary>
    /// Template ID if deployed from marketplace template
    /// </summary>
    public string? TemplateId { get; set; }
    
    /// <summary>
    /// Template name (cached for display)
    /// </summary>
    public string? TemplateName { get; set; }
    
    /// <summary>
    /// Template version used for deployment
    /// </summary>
    public string? TemplateVersion { get; set; }

    /// <summary>
    /// Which published version of the template this VM came from (<see cref="Models.TemplateVersion.Number"/>).
    /// 0 for VMs from before versions were kept, and for an author's own draft.
    /// </summary>
    public int TemplateVersionNumber { get; set; }

    /// <summary>Set while the VM is brought to a newer version of its template.</summary>
    public VmUpgrade? Upgrade { get; set; }

    /// <summary>Why the last upgrade failed.</summary>
    public VmUpgradeFailure? UpgradeFailure { get; set; }

    /// <summary>Which ports open to the internet by themselves. Null: all public ones of its template, and its web address.</summary>
    public List<int>? PublicPorts { get; set; }

    // =========================================================================
    // Service Readiness Tracking (per-service status via qemu-guest-agent)
    // =========================================================================

    /// <summary>
    /// Per-service readiness statuses.
    /// Always includes an implicit "System" entry (cloud-init completion).
    /// Additional entries come from template ExposedPorts.
    /// Updated via heartbeat from node agent.
    /// </summary>
    public List<VmServiceModel> Services { get; set; } = new();

    /// <summary>
    /// True when all services (including System) report Ready.
    /// </summary>
    [BsonIgnore]
    // Mirror VmInstance.IsFullyReady (node-agent): GuestAgentPing is a transport
    // diagnostic, not a readiness determinant. Keeps dashboard state consistent
    // with the node's reconciler view during virtio-channel hiccups.
    public bool IsFullyReady =>
        Services.Any(s => s.CheckType != CheckType.GuestAgentPing) &&
        Services.Where(s => s.CheckType != CheckType.GuestAgentPing)
                .All(s => s.Status == ServiceStatus.Ready);

    // =========================================================================
    // Lazysync & Replication State (updated each lazysync cycle)
    // =========================================================================

    /// <summary>
    /// How many different blocks of this VM's disk LazysyncManager has confirmed
    /// to be stored on enough other nodes. Replication is billed on this number,
    /// so it is counted from the checked blocks, not taken from the node's report.
    /// Null (billed as 0) until the first confirmation and after all copies are lost.
    /// </summary>
    public int? CurrentManifestBlockCount { get; set; }

    /// <summary>
    /// The nodes that hold this VM's confirmed blocks, each with its part of what
    /// replication costs (all parts add up to about 1). Measured at every check, on the
    /// blocks checked then. Null when <see cref="CurrentManifestBlockCount"/> is, and
    /// for VMs last checked before this was recorded.
    /// </summary>
    public Dictionary<string, decimal>? ReplicaShares { get; set; }

    /// <summary>
    /// What each node in <see cref="ReplicaShares"/> is paid per block of 1 MB and hour, as agreed
    /// when it started to keep a copy (<see cref="Services.Payment.CopyPricing"/>). Null for VMs last
    /// checked before this was recorded.
    /// </summary>
    public Dictionary<string, decimal>? ReplicaPrices { get; set; }

    /// <summary>
    /// Block size in KB for this VM's manifest type.
    /// Set from ManifestRecord.BlockSizeKb on first lazysync cycle. Informational:
    /// the node reports it, so billing uses the fixed 1 MB instead.
    /// </summary>
    public int CurrentManifestBlockSizeKb { get; set; } = BlockSizeConstants.VmOverlayKb;

    /// <summary>
    /// When the last successful lazysync cycle completed for this VM.
    /// Null for ephemeral VMs (ReplicationFactor == 0) and VMs not yet seeded.
    /// </summary>
    public DateTime? LastLazysyncAt { get; set; }

    /// <summary>Who can read the copies, for display only. Null until it was seen.</summary>
    public CopyReaders? CopyReaders { get; set; }

    /// <summary>
    /// How far copying the newest version of this VM's disk has come, for display only.
    /// Null while that version is fully copied, and before the first check.
    /// </summary>
    public CopyProgress? CopyProgress { get; set; }

    /// <summary>
    /// Current lazysync / migration status for this VM.
    /// Drives source-offline alerting and dashboard display.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LazysyncStatus LazysyncStatus { get; set; } = LazysyncStatus.Pending;

    /// <summary>
    /// The VM is down but has a confirmed copy, so it is going to be rebuilt from it.
    /// Tells owners apart from an Error that needs their attention. A held VM is
    /// never rebuilt automatically, so it is not recovering.
    /// </summary>
    [BsonIgnore]
    public bool IsRecovering =>
        Status == VmStatus.Error &&
        !ComplianceHold &&
        Spec.ReplicationFactor > 0 &&
        LazysyncStatus is LazysyncStatus.Migrating or LazysyncStatus.Recovering;

    // =========================================================================
    // Command Tracking (for reliable acknowledgement processing)
    // =========================================================================

    /// <summary>
    /// Set until a VM that is made from a snapshot runs. Its blocks are encrypted for the VM
    /// that the snapshot was taken of.
    /// </summary>
    [BsonIgnoreIfNull]
    public SnapshotOrigin? FromSnapshot { get; set; }

    /// <summary>
    /// Currently active command ID for this VM.
    /// Used for reliable command acknowledgement tracking.
    /// Cleared after command is acknowledged.
    /// </summary>
    public string? ActiveCommandId { get; set; }

    /// <summary>
    /// Type of the currently active command.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public NodeCommandType? ActiveCommandType { get; set; }

    /// <summary>
    /// Timestamp when the active command was issued.
    /// Used for timeout detection.
    /// </summary>
    public DateTime? ActiveCommandIssuedAt { get; set; }

    /// <summary>
    /// Its owner asked for a restart, and the node hasn't answered yet: it does once the VM
    /// has booted again. Status stays Running, so billing, copies and auto-resume go on.
    /// </summary>
    [BsonIgnore]
    public bool IsRestarting =>
        Status == VmStatus.Running && ActiveCommandType == NodeCommandType.RestartVm;

    /// <summary>
    /// Bounded chronological log of significant VM lifecycle events.
    /// Capped at 100 — oldest dropped when full. Persisted to MongoDB.
    /// </summary>
    public List<VmMessage> Messages { get; set; } = new();
}

public class VmSpec
{
    /// <summary>For asking the scheduler about other rules without touching the VM's own.</summary>
    public VmSpec Copy() => (VmSpec)MemberwiseClone();

    /// <summary>The same with another size.</summary>
    public VmSpec With(VmSize? size)
    {
        var spec = Copy();
        if (size == null) return spec;
        spec.VirtualCpuCores = size.VirtualCpuCores;
        spec.MemoryBytes = size.MemoryBytes;
        spec.DiskBytes = size.DiskBytes;
        spec.ComputePointCost = size.ComputePointCost;
        return spec;
    }

    /// <summary>What a node needs more for <paramref name="wanted"/> if it has this VM already.</summary>
    public VmSpec GrowthTo(VmSpec wanted)
    {
        var growth = wanted.Copy();
        growth.VirtualCpuCores = Math.Max(0, wanted.VirtualCpuCores - VirtualCpuCores);
        growth.MemoryBytes = Math.Max(0, wanted.MemoryBytes - MemoryBytes);
        growth.DiskBytes = Math.Max(0, wanted.DiskBytes - DiskBytes);
        growth.ComputePointCost = Math.Max(0, wanted.ComputePointCost - ComputePointCost);
        growth.GpuVramBytes = null;
        return growth;
    }

    public int VirtualCpuCores { get; set; } = 1;
    public long MemoryBytes { get; set; } = 2 * 1024L * 1024L * 1024L; // 2 GB
    //[BsonIgnore]
    //[JsonIgnore]
    //public long MemoryMb => MemoryBytes / (1024L * 1024L);
    public long DiskBytes { get; set; } = 20 * 1024L * 1024L * 1024L;
    //[BsonIgnore]
    //[JsonIgnore]
    //public long DiskGb => DiskBytes / (1024L * 1024L * 1024L);
    /// <summary>
    /// GPU access mode for this workload.
    /// None = no GPU, Passthrough = dedicated VFIO GPU, Proxied = shared GPU via proxy daemon.
    /// The scheduler uses this to filter nodes and the value is sent to the node agent in CreateVm payloads.
    /// </summary>
    public GpuMode GpuMode { get; set; } = GpuMode.None;

    /// <summary>
    /// VRAM quota for Proxied GPU access, in bytes.
    /// A customer's VM must name at least <see cref="LeastSharedVramBytes"/> (VmService).
    /// Carried through the CreateVm command and enforced by the node's GPU proxy daemon.
    /// Null = no quota (only VMs from before that rule). For Passthrough, the memory of the whole card.
    /// </summary>
    public long? GpuVramBytes { get; set; }

    public const long LeastSharedVramBytes = 1024L * 1024 * 1024;

    /// <summary>
    /// Convenience property: true when GpuMode requires any GPU access.
    /// Used by scheduling hard-filters and marketplace queries.
    /// </summary>
    [BsonIgnore]
    [JsonIgnore]
    public bool RequiresGpu => GpuMode != GpuMode.None;

    public string? GpuModel { get; set; }

    /// <summary>
    /// Deployment mode: VirtualMachine (default) or Container (GPU sharing).
    /// Auto-selected by scheduler when node supports GPU containers but not VFIO passthrough.
    /// </summary>
    public DeploymentMode DeploymentMode { get; set; } = DeploymentMode.VirtualMachine;

    /// <summary>
    /// Container image for Container deployment mode (e.g., "ollama/ollama:latest").
    /// Populated from template or user request.
    /// </summary>
    public string? ContainerImage { get; set; }

    // ========================================
    // COMPUTE POINT COST TRACKING
    // ========================================
    
    /// <summary>
    /// Preferred quality tier for scheduling (Guaranteed, Standard, Burstable)
    /// Default: Standard
    /// </summary>
    public QualityTier QualityTier { get; set; } = QualityTier.Standard;

    /// <summary>
    /// Compute point cost for this VM based on tier and vCPU count
    /// Calculated during scheduling: CpuCores � PointsPerVCpu[QualityTier]
    /// Examples on 2-core (16-point) node:
    /// - Guaranteed 1vCPU: 1 � 8 = 8 points
    /// - Standard 1vCPU: 1 � 4 = 4 points
    /// - Balanced 1vCPU: 1 � 2 = 2 points
    /// - Burstable 1vCPU: 1 � 1 = 1 point
    /// </summary>
    public int ComputePointCost { get; set; }

    // ========================================
    // SCHEDULING PREFERENCES
    // ========================================

    /// <summary>
    /// Maximum acceptable CPU overcommit ratio
    /// Example: 2.0 means accept up to 2:1 CPU overcommit
    /// If null, use tier default
    /// </summary>
    public double? MaxCpuOvercommitRatio { get; set; }

    /// <summary>
    /// Tags for advanced scheduling (anti-affinity, affinity, etc.)
    /// Example: { "app": "web", "env": "production" }
    /// </summary>
    public Dictionary<string, string> SchedulingTags { get; set; } = new();

    /// <summary>
    /// Scheduling constraints evaluated as a flat AND in FILTER 10 of
    /// <c>VmSchedulingService.ApplyHardFiltersAsync</c>. This is the sole
    /// scheduling mechanism for node selection requirements — locality,
    /// architecture, reputation, jurisdiction, country, GPU model, and
    /// any other per-node requirement is expressed here.
    ///
    /// <para>
    /// Each entry is a <c>{ target, operator, value }</c> triple validated
    /// at VM creation. Malformed entries are rejected with the failing
    /// constraint's index before any resource is allocated.
    /// </para>
    ///
    /// <para>
    /// Null or empty = no scheduling constraints beyond the fixed hard
    /// filters (tier eligibility, GPU mode, load, memory, obligations, KVM).
    /// </para>
    ///
    /// <para>See <c>docs/SCHEDULING.md</c> §7 for the full vocabulary.</para>
    /// </summary>
    public List<Constraint>? Constraints { get; set; }

    /// <summary>
    /// The extra terms of nodes that this VM's owner has accepted. Null: none, so the VM
    /// only goes to nodes that have none.
    /// </summary>
    public AcceptedTerms? AcceptedTerms { get; set; }

    // ========================================
    // IMAGE & ACCESS
    // ========================================
    public string ImageId { get; set; } = string.Empty;       // e.g., "ubuntu-22.04"

    /// <summary>
    /// HTTPS URL the node downloaded the base image from. Populated at first
    /// deploy by the orchestrator (via BaseImageUrlResolver) and round-tripped
    /// from the node's heartbeat. Carried into the migration CreateVmPayload
    /// so the target node fetches from the same source. See BASE_IMAGE_DESIGN.md §4.
    /// </summary>
    public string BaseImageUrl { get; set; } = string.Empty;

    /// <summary>
    /// SHA256 of the cached base image bytes the source overlay was authored
    /// against (lowercase hex, 64 chars). Empty at first deploy if the
    /// resolver has no recorded hash for this image yet — the node computes
    /// it on first download and reports back via heartbeat
    /// (SyncVmStateFromHeartbeatAsync adopts it). Non-empty when carried into
    /// a migration CreateVmPayload: the target MUST verify strictly.
    /// See BASE_IMAGE_DESIGN.md §4.
    /// </summary>
    public string BaseImageHash { get; set; } = string.Empty;

    // SSH key for access
    public string? SshPublicKey { get; set; }

    /// <summary>Over SSH only keys log in, no password. Written into the VM when it is made.</summary>
    public bool SshKeyOnly { get; set; }

    /// <summary>
    /// SSH username for terminal access. "root" for standard platform VMs;
    /// inherited from VmTemplate.DefaultUsername for marketplace deployments
    /// (e.g. "debian", "ubuntu", "user").
    /// </summary>
    public string SshUsername { get; set; } = "root";

    /// <summary>
    /// Wallet-encrypted password (stored permanently)
    /// Format: base64(iv):base64(ciphertext):base64(tag)
    /// </summary>
    public string? WalletEncryptedPassword { get; set; }

    // Cloud-init / user data
    public string? CloudInitUserData { get; set; }

    public int MaxConnections { get; set; } = -1; // -1 = unlimited

    // ========================================
    // BANDWIDTH TIER
    // ========================================

    /// <summary>
    /// Bandwidth tier for network rate limiting.
    /// Enforced via libvirt QoS on the VM's virtio network interface.
    /// Default: Unmetered (no artificial cap)
    /// </summary>
    public BandwidthTier BandwidthTier { get; set; } = BandwidthTier.Basic;

    // =========================================================================
    // REPLICATION
    // =========================================================================

    /// <summary>
    /// Number of block store providers that must hold the VM's overlay chunks
    /// before a lazysync version is considered confirmed.
    ///
    /// Supported values:
    ///   0 — Ephemeral. Lazysync skipped entirely. VM data is lost on node failure.
    ///       Use for stateless workloads, batch jobs, CI runners.
    ///   1 — Single replica. Survives if ≥1 block store provider holds the blocks.
    ///   3 — Standard (default). Survives loss of 2 provider nodes simultaneously.
    ///   5 — High availability. Survives loss of 4 provider nodes simultaneously.
    ///       Use for databases, ML checkpoints, critical stateful services.
    ///
    /// Immutable after VM creation. Default: 3 for tenant VMs, 0 for system VMs.
    /// Affects scheduling: replicationFactor > 0 requires an Active BlockStore
    /// on the target node.
    /// </summary>
    public int ReplicationFactor { get; set; } = 0;
}

public class VmMessage
{
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public VmMessageLevel Level { get; set; } = VmMessageLevel.Info;
    public string Source { get; set; } = string.Empty; // "scheduler", "healthmonitor", etc.
    public string Text { get; set; } = string.Empty;
}

public enum VmMessageLevel { Info, Warning, Error }

public class VmNetworkConfig
{
    public bool IsIpAssigned { get; set; }
    public string? PrivateIp { get; set; }
    public string? PublicIp { get; set; }

    public string? MacAddress { get; set; }
    public string? Hostname { get; set; }
    public List<PortMapping> PortMappings { get; set; } = new();
    public string? OverlayNetworkId { get; set; }

    /// <summary>
    /// Public IP of the node server hosting this VM (SSH jump host)
    /// </summary>
    public string? SshJumpHost { get; set; }

    /// <summary>
    /// Port for SSH jump host connection (2222 to bypass ISP blocks on port 22)
    /// Note: This is for SSH to the node, not the NodeAgent API port
    /// </summary>
    public int? SshJumpPort { get; set; } = 2222;

    /// <summary>
    /// Node Agent API endpoint (for web terminal WebSocket connections)
    /// Format: ws://{NodeAgentHost}:{NodeAgentPort}/api/vms/{vmId}/terminal
    /// </summary>
    public string? NodeAgentHost { get; set; }

    /// <summary>
    /// Node Agent API port (typically 5100)
    /// </summary>
    public int? NodeAgentPort { get; set; } = 5100;
}

public class PortMapping
{
    public int HostPort { get; set; }
    public int GuestPort { get; set; }
    public string Protocol { get; set; } = "tcp";   // tcp/udp
}

public class VmAccessInfo
{
    public string? SshHost { get; set; }
    public int SshPort { get; set; } = 22;
    public string? VncHost { get; set; }
    public int VncPort { get; set; } = 5900;
    public string? VncPassword { get; set; }
    public string? ConsoleWebSocketUrl { get; set; }
}

public class VmMetrics
{
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public double CpuUsagePercent { get; set; }
    public double MemoryUsagePercent { get; set; }
    public long DiskReadBytes { get; set; }
    public long DiskWriteBytes { get; set; }
    public long NetworkRxBytes { get; set; }
    public long NetworkTxBytes { get; set; }
}

public enum VmPowerState
{
    Off,
    Running,
    Paused
}

/// <summary>
/// Subdomain tier determines how VM subdomains are generated.
/// Free: base name + unique suffix (e.g., "my-app-a1b2")
/// Premium: exact name as-is, globally unique (e.g., "my-app") — future upgrade flow
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SubdomainTier
{
    /// <summary>
    /// Default tier. Name gets a unique hex suffix appended.
    /// Uniqueness checked per-owner. Assigned at VM creation.
    /// </summary>
    Free,

    /// <summary>
    /// Premium vanity subdomain. Name used as-is (no suffix).
    /// Uniqueness enforced globally across all users.
    /// Claimed via separate upgrade flow on VM dashboard.
    /// </summary>
    Premium
}

/// <summary>What LazysyncManager found when it last counted the copies of a VM's blocks.</summary>
public sealed class CopyProgress
{
    /// <summary>Different blocks that are on enough other nodes.</summary>
    public int Copied { get; init; }

    /// <summary>Different blocks the version consists of.</summary>
    public int Total { get; init; }

    /// <summary>
    /// Moving average over the checks so far, where newer ones count more (see <see cref="HalfLife"/>).
    /// Null if the check before can't be compared with this one; the average then starts again.
    /// </summary>
    public double? BlocksPerMinute { get; init; }

    /// <summary>The nodes whose block stores hold these copies.</summary>
    public List<string>? Holders { get; init; }

    /// <summary>
    /// One of the holders could not be asked. The copies it holds can't be counted then, so
    /// <see cref="Copied"/> stays at the last known number unless the others hold more.
    /// </summary>
    public bool HolderSilent { get; init; }

    public DateTime CheckedAt { get; init; }

    /// <summary>A reading this old counts half. One check apart, so the newest check makes up half the average.</summary>
    private static readonly TimeSpan HalfLife = TimeSpan.FromMinutes(5);

    /// <summary>Takes a new reading, made <paramref name="elapsed"/> after the one before, into the average.</summary>
    public static double Average(double? average, double latest, TimeSpan elapsed)
    {
        var olderWeight = Math.Pow(0.5, elapsed / HalfLife);
        return average is { } older ? older * olderWeight + latest * (1 - olderWeight) : latest;
    }

    /// <param name="lastKnown">Blocks that had copies when all holders last answered.</param>
    public static CopyProgress Measure(
        CopyProgress? previous, int copied, int lastKnown, int total, List<string> holders, bool holderSilent, DateTime now)
    {
        double? speed = null;
        if (previous is { HolderSilent: false } && !holderSilent && now > previous.CheckedAt)
        {
            var elapsed = now - previous.CheckedAt;
            var latest = Math.Max(0, (copied - previous.Copied) / elapsed.TotalMinutes);
            speed = Average(previous.BlocksPerMinute, latest, elapsed);
        }
        return new CopyProgress
        {
            Copied = holderSilent ? Math.Min(total, Math.Max(copied, lastKnown)) : copied,
            Total = total, BlocksPerMinute = speed, Holders = holders, HolderSilent = holderSilent, CheckedAt = now
        };
    }
}

/// <summary>
/// Replication and migration state for a VM's lazysync lifecycle.
/// </summary>
public enum LazysyncStatus
{
    /// <summary>
    /// Initial state. Lazysync has not yet run for this VM.
    /// Ephemeral VMs (ReplicationFactor == 0) stay here permanently.
    /// </summary>
    Pending = 0,

    /// <summary>
    /// Initial overlay seeding in progress (first lazysync cycle).
    /// confirmedVersion == 0 — no confirmed replica yet.
    /// </summary>
    Seeding = 1,

    /// <summary>
    /// All chunks in the latest manifest have ≥N providers confirmed in the DHT.
    /// VM is fully protected and can be migrated without data loss.
    /// </summary>
    Protected = 2,

    /// <summary>
    /// Replication is in progress or lagging — confirmedVersion < currentVersion.
    /// VM can still be migrated from confirmedVersion with minor data loss.
    /// </summary>
    Replicating = 3,

    /// <summary>
    /// Source node is offline. VM is being rescheduled to another node.
    /// Target node is fetching overlay blocks via bitswap.
    /// </summary>
    Migrating = 4,

    /// <summary>
    /// Source node is offline. confirmedVersion > 0 but chunks are under-replicated.
    /// Migration possible but with data loss since last confirmed version.
    /// </summary>
    Recovering = 5,

    /// <summary>
    /// Source node is offline. confirmedVersion == 0 (seeding never completed).
    /// VM disk state cannot be recovered — must be redeployed from scratch.
    /// </summary>
    Unrecoverable = 6,

    /// <summary>
    /// ReplicationFactor == 0 and source node is offline.
    /// Expected state — user opted into ephemeral semantics at creation time.
    /// No alert generated.
    /// </summary>
    Lost = 7
}

// DTOs for API
/// <summary>The end of a VM's private connections: see <see cref="Services.VmLineService"/>.</summary>
/// <param name="Address">The VM's own private address. It keeps it wherever it runs.</param>
public sealed record VmLineEnd(string Address)
{
    /// <summary>Of the key that the VM made for itself. Null until its node has reported it.</summary>
    public string? PublicKey { get; init; }

    /// <summary>The public keys of the VMs that it calls and that answer.</summary>
    public List<string> Up { get; init; } = [];

    /// <summary>Why the VM could not be set up.</summary>
    public string? Problem { get; init; }
}

public record CreateVmRequest(
    string Name,
    VmSpec Spec,
    VmCategory Category = VmCategory.Tenant,
    VmRole Role = VmRole.General,
    string? NodeId = null,
    Dictionary<string, string>? Labels = null,
    string? TemplateId = null,
    Dictionary<string, string>? EnvironmentVariables = null,
    // Phase 2: Custom cloud-init support (optional, overrides template)
    string? CustomCloudInit = null,
    // The number of a published version of the template. Null for the newest.
    int? TemplateVersion = null,
    // Which ports open to the internet by themselves (the template's public ones, the web address).
    // Null: all of them.
    List<int>? PublicPorts = null
);

public record CreateVmResponse(
    string VmId,
    VmStatus Status,
    string Message,
    string? Error = null,
    string? Password = null
);

public record VmActionRequest(
    VmAction Action
);

public record VmListResponse(
    List<VmSummaryDto> Vms,
    int TotalCount,
    int Page,
    int PageSize
);

public record VmSummaryDto(
    string Id,
    string Name,
    SubdomainTier SubdomainTier,
    VmStatus Status,
    VmPowerState PowerState,
    string? NodeId,
    string? NodePublicIp,       // Node's public IP for SSH access
    int? NodeAgentPort,         // Node's agent port (null = default 5100)
    VmSpec Spec,
    VmNetworkConfig NetworkConfig,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    string? TemplateId = null,
    List<VmServiceModel>? Services = null,
    bool ComplianceHold = false,
    decimal HourlyRateCrypto = 0m,
    DateTime? UnpaidStopAt = null,  // when it will be stopped because the balance ran out
    bool IsRecovering = false,      // down, and going to be rebuilt from its confirmed copy
    VmMove? Move = null,            // set while it is migrated to another node
    bool IsRestarting = false,      // running, but its restart isn't finished yet
    DateTime? MoveForTermsAt = null, // its node has new terms: when it is moved unless its owner accepts them
    VmUpgrade? Upgrade = null       // set while it is brought to a newer version of its template
);

/// <summary>One line of a VM's log, for the list over all VMs of an owner.</summary>
public record VmActivity(
    string VmId,
    string VmName,
    DateTime Timestamp,
    VmMessageLevel Level,
    string Source,
    string Text
);

public record VmDetailResponse(
    VirtualMachine Vm,
    HostNodeSummary? HostNode,
    CopyVersions? Copies
);

/// <summary>Which version of a VM's disk is the newest, and which one its copies hold.</summary>
/// <param name="Newest">The node makes one every few minutes if something changed.</param>
/// <param name="Complete">The newest that is complete on enough other nodes. 0: none.</param>
public record CopyVersions(int Newest, DateTime NewestSince, int Complete);

/// <summary>
/// What a tenant may see about the node hosting their VM. Deliberately not the
/// Node record itself: that carries the node's credential hash, token id,
/// operator wallet, obligations and other operator-side state.
/// </summary>
public record HostNodeSummary(
    string Id,
    string Name,
    string? Country,
    bool CountryConfirmed,
    string? Region,
    NodeTerms? Terms)
{
    public static HostNodeSummary From(Node node) =>
        new(node.Id, node.Name, node.Locality?.Country, node.Locality?.CountryConfirmed == true, node.Locality?.Region, node.Terms);
}