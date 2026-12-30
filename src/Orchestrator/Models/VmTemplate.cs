using MongoDB.Bson.Serialization.Attributes;
using DeCloud.Shared.Models;
using DeCloud.Shared.Enums;
using System.Text.Json;

namespace Orchestrator.Models;

/// <summary>
/// VM Template for marketplace - Pre-configured VM setup.
/// Templates can be platform-curated or user-created (community).
/// </summary>
public class VmTemplate
{
    // ============================================
    // IDENTITY
    // ============================================

    [BsonId]
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>
    /// Display name (e.g., "Stable Diffusion WebUI")
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// URL-friendly slug (e.g., "stable-diffusion-webui")
    /// </summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>
    /// Template version (e.g., "1.0.0")
    /// </summary>
    public string Version { get; set; } = "1.0.0";


    // ============================================
    // METADATA
    // ============================================

    /// <summary>
    /// Short description (280 chars max for card display)
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Full markdown description with usage instructions
    /// </summary>
    public string? LongDescription { get; set; }

    /// <summary>
    /// Category slug (e.g., "ai-ml", "web-apps", "dev-tools")
    /// </summary>
    public string Category { get; set; } = string.Empty;

    /// <summary>
    /// Tags for filtering and search
    /// </summary>
    public List<string> Tags { get; set; } = new();

    /// <summary>
    /// Icon/logo URL or emoji
    /// </summary>
    public string? IconUrl { get; set; }

    /// <summary>
    /// Screenshot URLs for template detail page
    /// </summary>
    public List<string> Screenshots { get; set; } = new();


    // ============================================
    // AUTHOR & ATTRIBUTION
    // ============================================

    /// <summary>
    /// Author ID (wallet address or "platform" for curated)
    /// </summary>
    public string AuthorId { get; set; } = "platform";

    /// <summary>
    /// Display name for author
    /// </summary>
    public string AuthorName { get; set; } = "DeCloud";

    /// <summary>
    /// Wallet address for template revenue payouts.
    /// Earnings from paid template deployments are added to it in the payout contract.
    /// </summary>
    public string? AuthorRevenueWallet { get; set; }

    /// <summary>
    /// License type (MIT, GPL-3.0, Apache-2.0, etc.)
    /// </summary>
    public string? License { get; set; }

    /// <summary>
    /// Source code or documentation URL
    /// </summary>
    public string? SourceUrl { get; set; }


    // ============================================
    // VM SPECIFICATIONS
    // ============================================

    /// <summary>
    /// Minimum viable specification
    /// </summary>
    public VmSpec MinimumSpec { get; set; } = new();

    /// <summary>
    /// Recommended specification for optimal performance
    /// </summary>
    public VmSpec RecommendedSpec { get; set; } = new();


    // ============================================
    // REQUIREMENTS
    // ============================================

    /// <summary>
    /// Whether this template requires a GPU-capable node.
    /// Used for marketplace filtering and display.
    /// </summary>
    public bool RequiresGpu { get; set; }

    /// <summary>
    /// Default GPU mode for this template.
    /// Passthrough = dedicated GPU (IOMMU required, best performance).
    /// Proxied = shared GPU (no IOMMU, cost-effective).
    /// None = no GPU needed.
    /// The user may override this when deploying (e.g., choose Proxied for cost savings).
    /// </summary>
    public GpuMode DefaultGpuMode { get; set; } = GpuMode.None;

    /// <summary>
    /// GPU requirement description (e.g., "RTX 3060 or better")
    /// </summary>
    public string? GpuRequirement { get; set; }

    /// <summary>
    /// Docker container image for container-based GPU deployment.
    /// When set, nodes without IOMMU (e.g. WSL2) will deploy this as a Docker container
    /// with --gpus all instead of a full VM with VFIO passthrough.
    /// Example: "ollama/ollama:latest", "vllm/vllm-openai:latest"
    /// </summary>
    public string? ContainerImage { get; set; }

    /// <summary>
    /// Required node capabilities (e.g., ["nvme", "high-bandwidth"])
    /// </summary>
    public List<string> RequiredCapabilities { get; set; } = new();


    // ============================================
    // CLOUD-INIT CONFIGURATION
    // ============================================

    /// <summary>
    /// Cloud-init YAML template with variable substitution
    /// Variables: ${DECLOUD_VM_ID}, ${DECLOUD_VM_NAME}, ${DECLOUD_PASSWORD}, etc.
    /// </summary>
    public string CloudInitTemplate { get; set; } = string.Empty;

    /// <summary>
    /// Authored (community) templates only: the raw role-layer cloud-init the
    /// author wrote and the form edits. Null for platform/seeded templates —
    /// their role lives in DeCloud.Builds git. When set, the create/update path
    /// composes it over base-tenant via TemplateComposer and stores the composed
    /// result in <see cref="CloudInitTemplate"/>, so deploy/render stays uniform
    /// across seeded and authored templates. Its presence is also the
    /// "authored, compose-managed" signal for the Phase-3 startup re-compose.
    /// </summary>
    public string? RoleCloudInit { get; set; }

    /// <summary>
    /// Variables declared by this template (design §2.2).
    ///
    /// <para>
    /// First-class metadata that drives:
    /// <list type="number">
    ///   <item>render-time substitution of statics</item>
    ///   <item>the node-local <c>/api/obligations/{role}/environment</c>
    ///     endpoint's response shape</item>
    ///   <item>the in-VM watcher's scope policy</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// Default empty list — pre-migration templates carry no declared variables;
    /// the legacy resolver fallback (P2.4) handles them. Templates added or
    /// updated after Phase 2 declare their variables explicitly here.
    /// </para>
    /// </summary>
    public List<TemplateVariable> Variables { get; set; } = new();

    // ============================================
    // ARTIFACTS
    // ============================================

    /// <summary>
    /// Files attached to this template, referenced by author-controlled URLs.
    /// The node agent fetches each artifact once from its SourceUrl, verifies
    /// SHA256, and serves it to VMs over virbr0. The platform stores only
    /// metadata (URL, SHA256, size) — never the bytes.
    ///
    /// Empty list = no artifacts (most tenant templates).
    /// System VM templates (system-relay, system-dht, system-blockstore) carry
    /// binary and script artifacts populated by TemplateSeederService.
    /// </summary>
    public List<TemplateArtifact> Artifacts { get; set; } = new();

    /// <summary>
    /// Monotonic revision counter. Starts at 1. Bumped whenever
    /// CloudInitTemplate or Artifacts[] changes in a way that should trigger
    /// re-deployment of running VMs using this template.
    ///
    /// Distinct from the display Version string (e.g., "2.0.0") — Revision is
    /// what the node-side reconciler compares against the running VM's tracked
    /// revision to detect drift.
    ///
    /// System templates: bumped by TemplateSeederService on each code change.
    /// Community templates: bumped manually by the author on publish.
    /// </summary>
    public int Revision { get; set; } = 1;

    /// <summary>
    /// Default environment variables for the template
    /// </summary>
    public Dictionary<string, string> DefaultEnvironmentVariables { get; set; } = new();

    /// <summary>
    /// Brings a running VM from the version before to this one: a script that runs in it as root.
    /// Empty: nothing has to change in a running VM. Null: there is no way, VMs of the version
    /// before stay as they are. It belongs to one version only, so the next one starts without.
    /// </summary>
    public string? UpgradeScript { get; set; }

    /// <summary>
    /// The way above works from every older version, not only from the one before. VMs skip the
    /// scripts in between: that is how an author gets them past one that always fails.
    /// </summary>
    public bool UpgradesFromAnyVersion { get; set; }

    /// <summary>A script goes into the VM in one call, which can't be longer.</summary>
    public const int LongestUpgradeScript = 32 * 1024;


    // ============================================
    // ACCESS & PORTS
    // ============================================

    /// <summary>
    /// Ports exposed by this template
    /// </summary>
    public List<TemplatePort> ExposedPorts { get; set; } = new();

    /// <summary>
    /// Default access URL template (e.g., "https://{vm-id}.decloud.app:7860")
    /// </summary>
    public string? DefaultAccessUrl { get; set; }

    /// <summary>
    /// Default username if application has one
    /// </summary>
    public string? DefaultUsername { get; set; }

    /// <summary>
    /// Whether to use DeCloud's generated password system
    /// </summary>
    public bool UseGeneratedPassword { get; set; } = true;


    // ============================================
    // MARKETPLACE STATS
    // ============================================

    /// <summary>
    /// Total number of times this template has been deployed
    /// </summary>
    public int DeploymentCount { get; set; }

    /// <summary>
    /// When this template was last deployed
    /// </summary>
    public DateTime? LastDeployedAt { get; set; }


    // ============================================
    // STATUS & VISIBILITY
    // ============================================

    /// <summary>
    /// Template status (Draft, Published, Archived)
    /// </summary>
    public TemplateStatus Status { get; set; } = TemplateStatus.Published;

    /// <summary>
    /// Template visibility: Public (in marketplace) or Private (author-only)
    /// </summary>
    public TemplateVisibility Visibility { get; set; } = TemplateVisibility.Public;

    /// <summary>
    /// Whether this template is featured on the marketplace
    /// </summary>
    public bool IsFeatured { get; set; }

    /// <summary>
    /// Whether this template has been verified/reviewed by the DeCloud team
    /// </summary>
    public bool IsVerified { get; set; } = true;

    /// <summary>
    /// Whether this is a community (user-created) template vs platform-curated
    /// </summary>
    public bool IsCommunity { get; set; }

    /// <summary>
    /// Admin (wallet) who approved or rejected this template. Null until reviewed.
    /// </summary>
    public string? ReviewedBy { get; set; }

    /// <summary>
    /// When this template was approved or rejected. Null until reviewed.
    /// </summary>
    public DateTime? ReviewedAt { get; set; }

    /// <summary>
    /// Why a community template was rejected. Shown to the author. Null unless Rejected.
    /// </summary>
    public string? RejectionReason { get; set; }

    /// <summary>
    /// Reserved for the deferred AI triage output (Decision 6). Null at launch; the
    /// manual reviewer's decision is captured in ReviewedBy / ReviewedAt / RejectionReason.
    /// </summary>
    public string? AiAssessment { get; set; }

    /// <summary>
    /// If set, this template is a draft revision of the Published template with this id.
    /// It is never listed or deployed under its own slug; on admin approval its payload is
    /// promoted onto the parent in place and this revision document is deleted. Null for
    /// originals and standalone templates. Omitted from the document when null so the
    /// partial idx_slug ($exists:false) covers originals and excludes revisions.
    /// </summary>
    [BsonIgnoreIfNull]
    public string? ParentTemplateId { get; set; }


    // ============================================
    // TIMESTAMPS
    // ============================================

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;


    // ============================================
    // PRICING (Infrastructure + Template Fee)
    // ============================================

    /// <summary>
    /// Estimated infrastructure cost per hour based on recommended spec
    /// </summary>
    public decimal EstimatedCostPerHour { get; set; }

    /// <summary>
    /// Template pricing model: Free or PerDeploy
    /// </summary>
    public TemplatePricingModel PricingModel { get; set; } = TemplatePricingModel.Free;

    /// <summary>
    /// One-time fee charged per deployment (USDC).
    /// Only applies when PricingModel == PerDeploy.
    /// Charged once the VM boots successfully.
    /// </summary>
    public decimal TemplatePrice { get; set; }

    /// <summary>On a VM whose fee for this template was charged.</summary>
    [BsonIgnore, System.Text.Json.Serialization.JsonIgnore]
    public string FeeSettledLabel => $"template_fee_settled:{Id}";

    /// <summary>
    /// What this VM's owner still has to pay once for the template. Nothing if it is free or
    /// their own, or if the author has no wallet to be paid to.
    /// </summary>
    public decimal FeeDue(VirtualMachine vm) =>
        PricingModel == TemplatePricingModel.PerDeploy && !string.IsNullOrEmpty(AuthorRevenueWallet) &&
        vm.OwnerId != AuthorId && !vm.Labels.ContainsKey(FeeSettledLabel)
            ? Math.Max(0m, TemplatePrice)
            : 0m;

    /// <summary>Why this user can't deploy the template, or null if they can.</summary>
    public string? WhyNotDeployable(string userId) =>
        Visibility == TemplateVisibility.Private && AuthorId != userId ? "Template not found."
        : Status == TemplateStatus.Archived ? "This template is no longer available."
        // Its author may try out a template before it is approved, nobody else.
        : Status != TemplateStatus.Published && AuthorId != userId ? "This template is not available for deployment."
        : null;

    /// <summary>Why a VM of this size can't be made from the template, or null if it can.</summary>
    /// <param name="now">What a VM has already is never refused, even below the minimum.</param>
    public string? WhyTooSmall(VmSpec spec, VmSpec? now = null)
    {
        if (MinimumSpec is not { } least) return null;
        const double gb = 1024.0 * 1024 * 1024;
        return spec.VirtualCpuCores < Math.Min(least.VirtualCpuCores, now?.VirtualCpuCores ?? int.MaxValue)
                ? $"This template needs at least {least.VirtualCpuCores} CPU core{(least.VirtualCpuCores == 1 ? "" : "s")}."
            : spec.MemoryBytes < Math.Min(least.MemoryBytes, now?.MemoryBytes ?? long.MaxValue)
                ? FormattableString.Invariant($"This template needs at least {least.MemoryBytes / gb:0.##} GB of memory.")
            : spec.DiskBytes < Math.Min(least.DiskBytes, now?.DiskBytes ?? long.MaxValue)
                ? FormattableString.Invariant($"This template needs at least {least.DiskBytes / gb:0.##} GB of disk.")
            : now == null && !QualityTierComparison.MeetsFloor(spec.QualityTier, least.QualityTier)
                ? $"This template requires at least the {least.QualityTier} tier."
            : null;
    }

    /// <summary>The customer's placement rules, and after them those that the author fixed.</summary>
    public List<Constraint> WithFixedRules(IEnumerable<Constraint>? rules)
    {
        static string Key(Constraint c) => $"{c.Target} {c.Operator} {JsonSerializer.Serialize(c.Value)}";
        return [.. (rules ?? []).Concat(MinimumSpec?.Constraints ?? []).DistinctBy(Key)];
    }

    /// <summary>Takes over what a template gathered, when new content replaces the old.</summary>
    public void KeepHistoryOf(VmTemplate old)
    {
        CreatedAt = old.CreatedAt;
        DeploymentCount = old.DeploymentCount;
        LastDeployedAt = old.LastDeployedAt;
        AverageRating = old.AverageRating;
        TotalReviews = old.TotalReviews;
        RatingDistribution = old.RatingDistribution;
    }

    // ============================================
    // BANDWIDTH
    // ============================================

    /// <summary>
    /// Default bandwidth tier for this template.
    /// Templates like "Private Browser" default to Standard (50 Mbps).
    /// </summary>
    public BandwidthTier DefaultBandwidthTier { get; set; } = BandwidthTier.Unmetered;


    // ============================================
    // RATINGS (denormalized for fast marketplace reads)
    // ============================================

    /// <summary>
    /// Average rating (1.0 - 5.0), recalculated on review changes
    /// </summary>
    public double AverageRating { get; set; }

    /// <summary>
    /// Total number of reviews
    /// </summary>
    public int TotalReviews { get; set; }

    /// <summary>
    /// Distribution of ratings: index 0 = 1-star count, index 4 = 5-star count
    /// </summary>
    public int[] RatingDistribution { get; set; } = new int[5];
}

/// <summary>
/// Template port configuration for exposed services.
/// Each port also serves as a service definition for readiness tracking.
/// </summary>
public class TemplatePort
{
    /// <summary>
    /// Port number (1-65535)
    /// </summary>
    public int Port { get; set; }

    /// <summary>
    /// Protocol (http, https, tcp, udp, ws, wss, both)
    /// </summary>
    public string Protocol { get; set; } = "http";

    /// <summary>
    /// Human-readable description (e.g., "PostgreSQL", "VS Code Server")
    /// Also used as the service name in readiness tracking UI.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Whether this port should be publicly accessible via ingress
    /// </summary>
    public bool IsPublic { get; set; } = true;

    /// <summary>
    /// Optional readiness check override for this service.
    /// If null, the check strategy is inferred from Protocol:
    ///   http/https/ws/wss → HttpGet on this port (path "/")
    ///   tcp               → TcpPort connect check
    ///   udp               → skip (connectionless)
    ///   both              → TcpPort connect check
    /// </summary>
    public ServiceCheck? ReadinessCheck { get; set; }

    /// <summary>
    /// How another VM that is connected to this port gets a login of its own. Null: it only gets
    /// the way to the port. Its scripts run as root, so only our own templates have them: the
    /// API neither takes nor shows them.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public LineLogin? LineLogin { get; set; }
}

/// <summary>
/// Shell scripts that run as root in the VM of this template. They get the user name in LINE_USER.
/// </summary>
public class LineLogin
{
    /// <summary>
    /// Makes the user, with the password in LINE_PASSWORD, or sets the password if the user is
    /// there. Can run again and again. A failure is tried again: the service may still be starting.
    /// </summary>
    public string Create { get; set; } = string.Empty;

    /// <summary>Shuts the login. Must not delete what was stored through it.</summary>
    public string Remove { get; set; } = string.Empty;

    /// <summary>More that a program has to know, such as DATABASE. Letters, digits and _ only.</summary>
    public Dictionary<string, string>? Values { get; set; }
}

/// <summary>
/// Defines how to check if a specific service inside a VM is ready.
/// Executed via qemu-guest-agent from the node agent (hypervisor channel, no network).
/// Modeled after Kubernetes readiness probes.
/// </summary>
public class ServiceCheck
{
    /// <summary>
    /// Check strategy to use
    /// </summary>
    public CheckStrategy Strategy { get; set; } = CheckStrategy.TcpPort;

    /// <summary>
    /// For HttpGet: URL path to check (e.g., "/health", "/api/v1/status").
    /// Default: "/"
    /// </summary>
    public string? HttpPath { get; set; }

    /// <summary>
    /// For ExecCommand: command to run inside VM via qemu-guest-agent.
    /// Exit code 0 = ready. (e.g., "pg_isready -U postgres")
    /// </summary>
    public string? ExecCommand { get; set; }

    /// <summary>
    /// Max seconds to wait before marking service as TimedOut.
    /// Default: 300 (5 minutes).
    /// </summary>
    public int TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// When true, the node agent re-checks this service periodically after
    /// it reaches Ready. A failed re-check reverts Ready → Failed.
    /// Use for services whose health endpoint carries pre-crash diagnostics
    /// (memory pressure, OOM count) that should be captured continuously.
    /// </summary>
    public bool LivenessCheck { get; set; } = false;
}

/// <summary>
/// Strategy for checking service readiness inside a VM.
/// All strategies are executed via qemu-guest-agent (hypervisor channel).
/// </summary>
public enum CheckStrategy
{
    /// <summary>
    /// TCP connect check: nc -zv -w2 localhost {port}
    /// </summary>
    TcpPort,

    /// <summary>
    /// HTTP GET check: curl -sf -o /dev/null localhost:{port}{path}
    /// </summary>
    HttpGet,

    /// <summary>
    /// Arbitrary command: execute inside VM, exit code 0 = ready
    /// </summary>
    ExecCommand
}

/// <summary>
/// Template lifecycle status
/// </summary>
public enum TemplateStatus
{
    /// <summary>
    /// Template is being created/edited, not visible in marketplace.
    /// Author can test-deploy their own draft templates.
    /// </summary>
    Draft,

    /// <summary>
    /// Template is live (visible per Visibility setting)
    /// </summary>
    Published,

    /// <summary>
    /// Template is no longer maintained/available
    /// </summary>
    Archived,

    /// <summary>
    /// Community template submitted for admin review — not listed or deployable by
    /// others until approved. The author may still test-deploy it.
    /// </summary>
    PendingReview,

    /// <summary>
    /// Community template rejected by admin review. Not listed or deployable by others;
    /// the author can read RejectionReason, edit, and republish (re-entering review).
    /// </summary>
    Rejected
}

/// <summary>
/// Template visibility in the marketplace
/// </summary>
public enum TemplateVisibility
{
    /// <summary>
    /// Visible in marketplace search, deployable by anyone
    /// </summary>
    Public,

    /// <summary>
    /// Not in marketplace, only the author can see and deploy
    /// </summary>
    Private
}

/// <summary>
/// How template authors charge for their templates
/// </summary>
public enum TemplatePricingModel
{
    /// <summary>
    /// No template fee — deployer only pays infrastructure costs
    /// </summary>
    Free,

    /// <summary>
    /// One-time fee per deployment, charged once the VM boots successfully.
    /// 85% to template author, 15% platform fee.
    /// </summary>
    PerDeploy
}
