using DeCloud.Shared.Enums;
using MongoDB.Bson;
using MongoDB.Driver;
using Orchestrator.Models;
using Orchestrator.Services;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Orchestrator.Persistence;

/// <summary>
/// Hybrid data store for the orchestrator.
/// Uses in-memory dictionaries for fast access with optional MongoDB persistence.
/// Implements write-through caching for production deployments.
/// </summary>
public class DataStore
{
    private readonly IMongoDatabase? _database;
    private readonly ILogger<DataStore> _logger;
    private readonly bool _useMongoDB;

    // ════════════════════════════════════════════════════════════════════════
    // Configuration Constants
    // ════════════════════════════════════════════════════════════════════════

    private static readonly TimeSpan NodeOnlineThreshold = TimeSpan.FromMinutes(5);

    // Thread-safe in-memory collections for fast access
    public ConcurrentDictionary<string, Node> ActiveNodes { get; } = new();
    public ConcurrentDictionary<string, VirtualMachine> ActiveVMs { get; } = new();
    // Pending commands for nodes (nodeId -> commands)
    /// <summary>
    /// Command registry for reliable command→VM tracking.
    /// Key: commandId, Value: CommandRegistration
    /// This provides a reliable way to look up which VM a command belongs to,
    /// independent of the VM's StatusMessage field.
    /// </summary>
    public ConcurrentDictionary<string, CommandRegistration> CommandRegistry { get; } = new();

    /// <summary>
    /// Short-lived record of AllocatePort commands acknowledged as FAILED, keyed by
    /// commandId. Lets the in-process waiter (DirectAccessService.WaitForPortAllocationAsync)
    /// fail fast on a definitive node/relay rejection instead of polling for a success that
    /// will never arrive.
    ///
    /// Why this is needed: CommandRegistry tracks a command's *issuance*, but its entry is
    /// removed on acknowledgement (TryCompleteCommand) and never held a result — so a failed
    /// acknowledgement leaves no signal the waiter can observe. This retains only the failure
    /// outcome, and only for AllocatePort (the sole command type with a waiter), which always
    /// consumes it. A short TTL prune guards the edge where a failure arrives after its waiter
    /// has already given up.
    /// </summary>
    private readonly ConcurrentDictionary<string, (DateTime RecordedAt, string Error)> _allocatePortFailures = new();
    private static readonly TimeSpan AllocatePortFailureTtl = TimeSpan.FromMinutes(2);

    public ConcurrentDictionary<string, ConcurrentQueue<NodeCommand>> PendingCommands { get; } = new();
    public ConcurrentDictionary<string, NodeCommand> PendingCommandAcks { get; } = new();
    public ConcurrentDictionary<string, User> Users { get; } = new();
    public ConcurrentDictionary<string, VmImage> Images { get; } = new();
    public ConcurrentDictionary<string, VmPricingTier> PricingTiers { get; } = new();

    // Event history (for debugging/auditing)
    public ConcurrentQueue<OrchestratorEvent> EventHistory { get; } = new();
    private const int MaxEventHistory = 10000;

    // MongoDB Collections (null if not configured)
    private IMongoCollection<Node>? NodesCollection =>
        _database?.GetCollection<Node>("nodes");
    private IMongoCollection<VirtualMachine>? VmsCollection =>
        _database?.GetCollection<VirtualMachine>("vms");
    private IMongoCollection<User>? UsersCollection =>
        _database?.GetCollection<User>("users");
    private IMongoCollection<VmImage>? ImagesCollection =>
        _database?.GetCollection<VmImage>("images");
    private IMongoCollection<VmPricingTier>? PricingTiersCollection =>
        _database?.GetCollection<VmPricingTier>("pricingTiers");
    private IMongoCollection<ManifestRecord>? ManifestsCollection =>
        _database?.GetCollection<ManifestRecord>("blockstore_manifests");
    private IMongoCollection<OrchestratorEvent>? EventsCollection =>
        _database?.GetCollection<OrchestratorEvent>("events");
    private IMongoCollection<UsageRecord>? UsageRecordsCollection =>
        _database?.GetCollection<UsageRecord>("usageRecords");
    private IMongoCollection<VmTemplate>? TemplatesCollection =>
        _database?.GetCollection<VmTemplate>("vmTemplates");
    private IMongoCollection<TemplateVersion>? TemplateVersionsCollection =>
        _database?.GetCollection<TemplateVersion>("vmTemplateVersions");
    private IMongoCollection<TemplateCategory>? CategoriesCollection =>
        _database?.GetCollection<TemplateCategory>("templateCategories");
    private IMongoCollection<MarketplaceReview>? ReviewsCollection =>
        _database?.GetCollection<MarketplaceReview>("marketplaceReviews");

    private IMongoCollection<Solution>? SolutionsCollection =>
        _database?.GetCollection<Solution>("solutions");
    private IMongoCollection<VmSnapshot>? SnapshotsCollection =>
        _database?.GetCollection<VmSnapshot>("vmSnapshots");

    public DataStore(
        IMongoDatabase? database,
        ILogger<DataStore> logger)
    {
        _database = database;
        _logger = logger;
        _useMongoDB = database != null;

        if (_useMongoDB)
        {
            _logger.LogInformation("DataStore configured with MongoDB persistence");
            CreateIndexes();
        }
        else
        {
            _logger.LogWarning("DataStore running in-memory only - data will not persist!");
        }

        SeedDefaultData();
    }

    /// <summary>
    /// Create MongoDB indexes for optimal query performance.
    /// Uses safe index creation that handles existing indexes properly.
    /// </summary>
    private void CreateIndexes()
    {
        if (!_useMongoDB) return;

        try
        {
            _logger.LogInformation("Creating MongoDB indexes...");

            // Nodes indexes
            var nodeIndexes = new[]
            {
            new CreateIndexModel<Node>(
                Builders<Node>.IndexKeys.Ascending(n => n.WalletAddress), // an owner may have several nodes
                new CreateIndexOptions { Name = "idx_wallet" }),
            new CreateIndexModel<Node>(
                Builders<Node>.IndexKeys.Ascending(n => n.Status),
                new CreateIndexOptions { Name = "idx_status" }),
            new CreateIndexModel<Node>(
                Builders<Node>.IndexKeys.Ascending(n => n.LastHeartbeat),
                new CreateIndexOptions { Name = "idx_heartbeat" }),
            new CreateIndexModel<Node>(
                Builders<Node>.IndexKeys.Ascending(n => n.Locality.Region).Ascending(n => n.Locality.Zone),
                new CreateIndexOptions { Name = "idx_region_zone" })
            };

            TryCreateIndexesAsync(NodesCollection!, "nodes", nodeIndexes).Wait();

            // VMs indexes
            var vmIndexes = new[]
            {
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.OwnerId),
                new CreateIndexOptions { Name = "idx_owner" }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.NodeId),
                new CreateIndexOptions { Name = "idx_node" }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.Move!.TargetNodeId),
                new CreateIndexOptions { Name = "idx_moving_to", Sparse = true }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.NonCompliantSince),
                new CreateIndexOptions { Name = "idx_non_compliant", Sparse = true }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.MoveForTermsAt),
                new CreateIndexOptions { Name = "idx_move_for_terms", Sparse = true }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.Status),
                new CreateIndexOptions { Name = "idx_status" }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Ascending(v => v.OwnerWallet),
                new CreateIndexOptions { Name = "idx_wallet" }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys.Descending(v => v.CreatedAt),
                new CreateIndexOptions { Name = "idx_created" }),
            new CreateIndexModel<VirtualMachine>(
                Builders<VirtualMachine>.IndexKeys
                    .Ascending(v => v.OwnerId)
                    .Descending(v => v.CreatedAt),
                new CreateIndexOptions { Name = "idx_owner_created" })
            };

            TryCreateIndexesAsync(VmsCollection!, "vms", vmIndexes).Wait();

            // Users indexes
            var userIndexes = new[]
            {
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(u => u.WalletAddress),
                new CreateIndexOptions { Name = "idx_wallet", Unique = true }),
            new CreateIndexModel<User>(
                Builders<User>.IndexKeys.Ascending(u => u.Status),
                new CreateIndexOptions { Name = "idx_status" })
            };

            TryCreateIndexesAsync(UsersCollection!, "users", userIndexes).Wait();

            // Events indexes
            var eventIndexes = new[]
            {
            new CreateIndexModel<OrchestratorEvent>(
                Builders<OrchestratorEvent>.IndexKeys.Descending(e => e.Timestamp),
                new CreateIndexOptions { Name = "idx_timestamp" }),
            new CreateIndexModel<OrchestratorEvent>(
                Builders<OrchestratorEvent>.IndexKeys.Ascending(e => e.Type),
                new CreateIndexOptions { Name = "idx_type" }),
            new CreateIndexModel<OrchestratorEvent>(
                Builders<OrchestratorEvent>.IndexKeys.Ascending(e => e.ResourceId),
                new CreateIndexOptions { Name = "idx_resource" }),
            new CreateIndexModel<OrchestratorEvent>(
                Builders<OrchestratorEvent>.IndexKeys.Ascending(e => e.UserId),
                new CreateIndexOptions { Name = "idx_user" })
            };

            TryCreateIndexesAsync(EventsCollection!, "events", eventIndexes).Wait();

            // UsageRecords indexes
            var usageIndexes = new[]
            {
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.UserId).Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "idx_user_timestamp" }),
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.VmId),
                new CreateIndexOptions { Name = "idx_vm" }),
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.SettledOnChain).Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "idx_settled_created" }),
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.PayeeWallet),
                new CreateIndexOptions { Name = "idx_payee" }),
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.NodeId),
                new CreateIndexOptions { Name = "idx_node" }),
            new CreateIndexModel<UsageRecord>(
                Builders<UsageRecord>.IndexKeys.Ascending(r => r.SettlementTxHash),
                new CreateIndexOptions { Name = "idx_settlement_tx" })
            };
            TryCreateIndexesAsync(UsageRecordsCollection!, "usageRecords", usageIndexes).Wait();

            TryCreateIndexesAsync(TemplateVersionsCollection!, "vmTemplateVersions",
            [
                new CreateIndexModel<TemplateVersion>(
                    Builders<TemplateVersion>.IndexKeys.Ascending(v => v.TemplateId).Descending(v => v.Number),
                    new CreateIndexOptions { Name = "idx_template_number" })
            ]).Wait();

            TryCreateIndexesAsync(SolutionsCollection!, "solutions",
            [
                new CreateIndexModel<Solution>(
                    Builders<Solution>.IndexKeys.Ascending(s => s.OwnerId),
                    new CreateIndexOptions { Name = "idx_owner" })
            ]).Wait();

            TryCreateIndexesAsync(SnapshotsCollection!, "vmSnapshots",
            [
                new CreateIndexModel<VmSnapshot>(
                    Builders<VmSnapshot>.IndexKeys.Ascending(s => s.OwnerId),
                    new CreateIndexOptions { Name = "idx_owner" }),
                new CreateIndexModel<VmSnapshot>(
                    Builders<VmSnapshot>.IndexKeys.Ascending(s => s.State),
                    new CreateIndexOptions { Name = "idx_state" })
            ]).Wait();

            // Template indexes
            var templateIndexes = new[]
            {
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys
                    .Ascending(t => t.Slug)
                    .Ascending(t => t.ParentTemplateId),
                new CreateIndexOptions
                {
                    Name = "idx_slug",
                    Unique = true
                    // Slug uniqueness is a property of real listings. Canonical templates
                    // index as (Slug, null) — unique among themselves. A revision indexes
                    // as (Slug, ParentTemplateId) so it can share its parent's slug.
                    // MongoDB partial indexes cannot express { $exists: false }, so the
                    // discriminator lives in the key instead of a partial filter.
                }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Ascending(t => t.Category),
                new CreateIndexOptions { Name = "idx_category" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Ascending(t => t.Status),
                new CreateIndexOptions { Name = "idx_status" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Descending(t => t.DeploymentCount),
                new CreateIndexOptions { Name = "idx_deployment_count" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Ascending(t => t.IsFeatured),
                new CreateIndexOptions { Name = "idx_featured" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Descending(t => t.CreatedAt),
                new CreateIndexOptions { Name = "idx_created" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Ascending(t => t.AuthorId),
                new CreateIndexOptions { Name = "idx_author" }),
            new CreateIndexModel<VmTemplate>(
                Builders<VmTemplate>.IndexKeys.Ascending(t => t.Visibility),
                new CreateIndexOptions { Name = "idx_visibility" })
            };
            // Migration: a pre-existing single-field idx_slug must be dropped so the
            // compound (Slug, ParentTemplateId) definition above replaces it (otherwise a
            // revision sharing its parent's slug hits a duplicate-key error). Keyed on the
            // index key shape — idempotent: once compound, this leaves it alone. Needed
            // because TryCreateIndexesAsync compares unique/sparse but not key patterns.
            try
            {
                var slugIdx = TemplatesCollection!.Indexes.List().ToList()
                    .FirstOrDefault(d => d.GetValue("name", "").AsString == "idx_slug");
                if (slugIdx != null && !slugIdx["key"].AsBsonDocument.Contains("ParentTemplateId"))
                {
                    TemplatesCollection!.Indexes.DropOne("idx_slug");
                    _logger.LogInformation("Migrated idx_slug → compound unique (Slug, ParentTemplateId)");
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "idx_slug compound-index migration check failed");
            }

            // Slug uniqueness is a security invariant (duplicate slugs enable listing
            // spoofing) — surface failure loudly instead of letting the blanket
            // "indexes created successfully" line mask it.
            if (!TryCreateIndexesAsync(TemplatesCollection!, "vmTemplates", templateIndexes).Result)
            {
                _logger.LogError(
                    "SECURITY: vmTemplates indexes failed — unique slug constraint is NOT " +
                    "enforced at the database level until this is resolved");
            }

            // Category indexes
            var categoryIndexes = new[]
            {
            new CreateIndexModel<TemplateCategory>(
                Builders<TemplateCategory>.IndexKeys.Ascending(c => c.Slug),
                new CreateIndexOptions { Name = "idx_slug", Unique = true }),
            new CreateIndexModel<TemplateCategory>(
                Builders<TemplateCategory>.IndexKeys.Ascending(c => c.DisplayOrder),
                new CreateIndexOptions { Name = "idx_display_order" })
            };

            TryCreateIndexesAsync(CategoriesCollection!, "templateCategories", categoryIndexes).Wait();

            // MarketplaceReview indexes
            var reviewIndexes = new[]
            {
            new CreateIndexModel<MarketplaceReview>(
                Builders<MarketplaceReview>.IndexKeys
                    .Ascending(r => r.ResourceType)
                    .Ascending(r => r.ResourceId),
                new CreateIndexOptions { Name = "idx_resource" }),
            new CreateIndexModel<MarketplaceReview>(
                Builders<MarketplaceReview>.IndexKeys.Ascending(r => r.ReviewerId),
                new CreateIndexOptions { Name = "idx_reviewer" }),
            new CreateIndexModel<MarketplaceReview>(
                Builders<MarketplaceReview>.IndexKeys.Descending(r => r.CreatedAt),
                new CreateIndexOptions { Name = "idx_created" }),
            new CreateIndexModel<MarketplaceReview>(
                Builders<MarketplaceReview>.IndexKeys
                    .Ascending(r => r.ResourceType)
                    .Ascending(r => r.ResourceId)
                    .Ascending(r => r.ReviewerId),
                new CreateIndexOptions { Name = "idx_unique_review", Unique = true })
            };

            TryCreateIndexesAsync(ReviewsCollection!, "marketplaceReviews", reviewIndexes).Wait();

            var blockstoreManifestIndexes = new[]{
                new CreateIndexModel<ManifestRecord>(
                Builders<ManifestRecord>.IndexKeys.Ascending(m => m.VmId),
                new CreateIndexOptions { Unique = true, Name = "manifest_vmId_unique" }),
                new CreateIndexModel<ManifestRecord>(
                Builders<ManifestRecord>.IndexKeys.Ascending(m => m.RegisteredAt),
                new CreateIndexOptions { Name = "manifest_registeredAt" })
            };

            TryCreateIndexesAsync(ManifestsCollection!, "blockstoreManifests", blockstoreManifestIndexes).Wait();

            _logger.LogInformation("✓ MongoDB index creation pass completed (per-collection failures, if any, are logged above as ERR)");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create MongoDB indexes");
            // Don't throw - indexes are optimization, not critical
            // The application can still function without indexes, just slower
        }
    }

    /// <summary>
    /// Load state from MongoDB on startup
    /// </summary>
    public async Task LoadStateFromDatabaseAsync()
    {
        if (!_useMongoDB)
        {
            _logger.LogInformation("Skipping database load - MongoDB not configured");
            return;
        }

        _logger.LogInformation("Loading state from MongoDB...");
        var startTime = DateTime.UtcNow;

        try
        {
            await UsageLedgerMigration.RunAsync(_database!, _logger);

            // Load ONLY online nodes (heartbeat within last 5 minutes)
            var onlineNodesCutoff = DateTime.UtcNow - NodeOnlineThreshold;
            var nodes = await NodesCollection!
                .Find(n => n.LastHeartbeat > onlineNodesCutoff)
                .ToListAsync();

            foreach (var node in nodes)
            {
                ActiveNodes.TryAdd(node.Id, node);
            }

            // Load VMs (exclude deleted)
            var vms = await VmsCollection!
                .Find(vm => vm.Status != VmStatus.Deleted)
                .ToListAsync();
            foreach (var vm in vms)
            {
                ActiveVMs.TryAdd(vm.Id, vm);
            }

            // Load Users
            var users = await UsersCollection!.Find(_ => true).ToListAsync();
            foreach (var user in users)
            {
                Users.TryAdd(user.Id, user);
            }

            // Load Images
            var images = await ImagesCollection!.Find(_ => true).ToListAsync();
            foreach (var image in images)
            {
                Images.TryAdd(image.Id, image);
            }

            // Load Pricing Tiers
            var tiers = await PricingTiersCollection!.Find(_ => true).ToListAsync();
            foreach (var tier in tiers)
            {
                PricingTiers.TryAdd(tier.Id, tier);
            }

            var elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;

            _logger.LogInformation(
                "✓ Active state loaded in {Elapsed}ms: {Nodes} online nodes, {VMs} active VMs, " +
                "{Users} users, {Images} images, {Tiers} pricing tiers",
                elapsed, nodes.Count, vms.Count, users.Count,
                images.Count, tiers.Count);

            // Log memory estimate
            var estimatedMemoryMB = (nodes.Count * 5 + vms.Count * 10 +
                                    users.Count * 2) / 1024;
            _logger.LogInformation(
                "📊 Estimated memory usage: ~{Memory}MB (hot data only)",
                estimatedMemoryMB);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load state from MongoDB");
            throw;
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    // NODE METHODS
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>Whether nobody can reach the node: it is behind CGNAT and no relay works for it.</summary>
    public async Task<bool> LacksRelayAsync(Node node) =>
        node.IsBehindCgnat
        && (node.CgnatInfo?.AssignedRelayNodeId is not { Length: > 0 } relayNodeId
            || (await GetNodeAsync(relayNodeId))?.RelayInfo?.IsWorking != true);

    /// <summary>
    /// Get node by ID - checks hot cache first, then queries MongoDB
    /// </summary>
    public async Task<Node?> GetNodeAsync(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return null;

        // Try hot cache first (fast path)
        if (ActiveNodes.TryGetValue(nodeId, out var cachedNode))
        {
            return cachedNode;
        }

        // Not in cache - query MongoDB (cold path)
        if (!_useMongoDB) return null;

        var node = await NodesCollection!
            .Find(n => n.Id == nodeId)
            .FirstOrDefaultAsync();

        return node;
    }

    /// <summary>
    /// Get all online nodes - returns in-memory collection (fast)
    /// </summary>
    public IEnumerable<Node> GetActiveNodes()
    {
        return ActiveNodes.Values;
    }

    /// <summary>
    /// Get all nodes (including offline) - queries MongoDB
    /// </summary>
    public async Task<List<Node>> GetAllNodesAsync(NodeStatus? statusFilter = null)
    {
        if (!_useMongoDB) return ActiveNodes.Values.ToList();

        var filter = statusFilter.HasValue
            ? Builders<Node>.Filter.Eq(n => n.Status, statusFilter.Value)
            : Builders<Node>.Filter.Empty;

        return await NodesCollection!
            .Find(filter)
            .ToListAsync();
    }

    public async Task<List<Node>?> GetNodesByUser(string userId)
    {
        if (string.IsNullOrEmpty(userId)) return null;

        if (!Users.TryGetValue(userId, out var user))
        {
            user = UsersCollection.Find(u => u.Id == userId).FirstOrDefault();
        }

        if (user == null) return null;

        return ActiveNodes.Values
            .Where(vm => vm.WalletAddress == user?.WalletAddress)
            .ToList();
    }

    /// <summary>
    /// Save or update a node (write-through to MongoDB with retry)
    /// </summary>
    /// <summary>
    /// Save node - writes to MongoDB and updates hot cache if online
    /// </summary>
    public async Task SaveNodeAsync(Node node)
    {
        // Determine if node is "hot" (online)
        var isOnline = (DateTime.UtcNow - node.LastHeartbeat) < NodeOnlineThreshold;

        if (isOnline)
        {
            // Hot node - keep in memory
            ActiveNodes[node.Id] = node;
        }
        else
        {
            // Cold node - remove from memory if present
            ActiveNodes.TryRemove(node.Id, out _);
        }

        // Always persist to MongoDB
        if (_useMongoDB)
        {
            await RetryMongoOperationAsync(async () =>
            {
                await NodesCollection!.ReplaceOneAsync(
                    n => n.Id == node.Id,
                    node,
                    new ReplaceOptions { IsUpsert = true });
            }, $"persist node {node.Id}");
        }
    }

    /// <summary>
    /// Delete a node (write-through to MongoDB)
    /// </summary>
    public async Task DeleteNodeAsync(string nodeId)
    {
        // Memory holds only nodes heard from recently; a silent node is still in the database.
        ActiveNodes.TryRemove(nodeId, out _);

        if (_useMongoDB)
        {
            await RetryMongoOperationAsync(async () =>
            {
                await NodesCollection!.DeleteOneAsync(n => n.Id == nodeId);
            }, $"delete node {nodeId}");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // VM OPERATIONS - Hot/Cold Separation
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get VM by ID - checks hot cache first, then queries MongoDB
    /// </summary>
    public async Task<VirtualMachine?> GetVmAsync(string vmId)
    {
        // Try hot cache first (active VMs)
        if (ActiveVMs.TryGetValue(vmId, out var cachedVm))
        {
            return cachedVm;
        }

        // Not in cache - query MongoDB (stopped/deleted VMs)
        if (!_useMongoDB) return null;

        var vm = await VmsCollection!
            .Find(v => v.Id == vmId)
            .FirstOrDefaultAsync();

        return vm;
    }

    /// <summary>Whether any VM on record matches, deleted ones included.</summary>
    public async Task<bool> AnyVmEverAsync(System.Linq.Expressions.Expression<Func<VirtualMachine, bool>> filter) =>
        _useMongoDB
            ? await VmsCollection!.Find(filter).AnyAsync()
            : ActiveVMs.Values.Any(filter.Compile());

    public async Task<List<VirtualMachine>> GetAllVMsAsync()
    {
        if (!_useMongoDB) return ActiveVMs.Values.ToList();

        return await VmsCollection!
            .Find(_ => true)
            .ToListAsync();
    }

    /// <summary>
    /// The VMs that have copies on other nodes, stopped ones included: those are not kept in memory.
    /// </summary>
    public async Task<List<VirtualMachine>> GetVmsWithCopiesAsync()
    {
        if (!_useMongoDB)
            return ActiveVMs.Values
                .Where(vm => (vm.Spec.ReplicationFactor > 0 || vm.Move != null) && vm.Status != VmStatus.Deleted)
                .ToList();

        return await VmsCollection!
            .Find(vm => (vm.Spec.ReplicationFactor > 0 || vm.Move != null) && vm.Status != VmStatus.Deleted)
            .ToListAsync();
    }

    /// <summary>VMs on their way to a node that isn't theirs yet.</summary>
    public async Task<List<VirtualMachine>> GetVmsMovingToAsync(string nodeId) =>
        await VmsCollection!.Find(vm => vm.Move!.TargetNodeId == nodeId && vm.NodeId != nodeId).ToListAsync();

    public async Task<List<string>> GetMovingVmIdsAsync() =>
        await VmsCollection!.Find(Builders<VirtualMachine>.Filter.Gt(vm => vm.Move!.TargetNodeId, ""))
            .Project(vm => vm.Id).ToListAsync();

    public async Task<List<string>> GetUpgradingVmIdsAsync() =>
        await VmsCollection!.Find(Builders<VirtualMachine>.Filter.Gt(vm => vm.Upgrade!.Id, ""))
            .Project(vm => vm.Id).ToListAsync();

    /// <summary>VMs on nodes that have extra terms, and those that wait to be moved because of such terms.</summary>
    public async Task<List<string>> GetVmIdsWithNodeTermsAsync()
    {
        var nodes = ActiveNodes.Values.Where(node => node.Terms != null).Select(node => node.Id).ToList();
        return await VmsCollection!.Find(vm => (nodes.Contains(vm.NodeId!) || vm.MoveForTermsAt > DateTime.MinValue) &&
                                               vm.Role == VmRole.General && vm.Status != VmStatus.Deleted)
            .Project(vm => vm.Id).ToListAsync();
    }

    /// <summary>Customers' VMs on this node whose owners haven't accepted its terms.</summary>
    public async Task<int> CountVmsWithoutTermsAsync(Node node) =>
        node.Terms == null ? 0 : (await GetVmsByNodeAsync(node.Id)).Count(vm => NodeTerms.MissingFor(vm, node));

    /// <summary>Customers' running VMs, by node: they share its line.</summary>
    public async Task<Dictionary<string, int>> CountRunningVmsAsync() =>
        (await VmsCollection!.Find(vm => vm.Role == VmRole.General && vm.Status == VmStatus.Running)
            .Project(vm => vm.NodeId).ToListAsync())
            .Where(id => id != null).GroupBy(id => id!).ToDictionary(vms => vms.Key, vms => vms.Count());

    /// <summary>VMs that got less than was rented on their node when their owners checked, by node.</summary>
    public async Task<Dictionary<string, int>> CountLowChecksAsync() =>
        (await VmsCollection!.Find(vm => vm.LastCheck != null && vm.Status != VmStatus.Deleted).ToListAsync())
            .Where(vm => vm.LastCheck is { IsLow: true } check && check.NodeId == vm.NodeId)
            .GroupBy(vm => vm.NodeId).ToDictionary(vms => vms.Key, vms => vms.Count());

    /// <summary>Running VMs whose node breaks their placement rules and that aren't moving yet.</summary>
    public async Task<List<string>> GetNonCompliantVmIdsAsync() =>
        await VmsCollection!.Find(vm => vm.NonCompliantSince > DateTime.MinValue && vm.Status == VmStatus.Running &&
                                        vm.Move == null && vm.Role == VmRole.General)
            .Project(vm => vm.Id).ToListAsync();

    /// <summary>
    /// Those of the given VMs that no longer have copies: they were deleted, or never had any
    /// but for a move that is over. Also the snapshots among them that are not kept any more.
    /// An unknown one is not among them.
    /// </summary>
    public async Task<List<string>> GetDeletedVmsAsync(IEnumerable<string> vmIds)
    {
        var ids = vmIds.Distinct().ToList();
        if (!_useMongoDB)
            return ids.Where(id => ActiveVMs.TryGetValue(id, out var vm) &&
                                   (vm.Status == VmStatus.Deleted || vm.Spec.ReplicationFactor == 0 && vm.Move == null)).ToList();

        var gone = await VmsCollection!
            .Find(vm => ids.Contains(vm.Id) &&
                        (vm.Status == VmStatus.Deleted || vm.Spec.ReplicationFactor == 0 && vm.Move == null))
            .Project(vm => vm.Id)
            .ToListAsync();
        gone.AddRange(await SnapshotsCollection!
            .Find(s => ids.Contains(s.Id) && (s.State == VmSnapshotState.Failed || s.State == VmSnapshotState.Deleted))
            .Project(s => s.Id)
            .ToListAsync());
        return gone;
    }

    // Snapshots are always read from the database: nothing needs them often.

    /// <summary>All that are taken or kept now, the oldest first.</summary>
    public async Task<List<VmSnapshot>> GetLiveSnapshotsAsync(string? ownerId = null)
    {
        if (!_useMongoDB) return [];
        VmSnapshotState[] live = [VmSnapshotState.Taking, VmSnapshotState.Copying, VmSnapshotState.Ready];
        return await SnapshotsCollection!
            .Find(s => live.Contains(s.State) && (ownerId == null || s.OwnerId == ownerId))
            .SortBy(s => s.CreatedAt).ToListAsync();
    }

    /// <summary>What an owner sees: also those that failed, until they remove them.</summary>
    public async Task<List<VmSnapshot>> GetSnapshotsAsync(string ownerId, string? vmId = null) =>
        _useMongoDB
            ? await SnapshotsCollection!
                .Find(s => s.OwnerId == ownerId && (vmId == null || s.VmId == vmId) && s.State != VmSnapshotState.Deleted)
                .SortBy(s => s.CreatedAt).ToListAsync()
            : [];

    public async Task<VmSnapshot?> GetSnapshotAsync(string id) =>
        _useMongoDB ? await SnapshotsCollection!.Find(s => s.Id == id).FirstOrDefaultAsync() : null;

    /// <summary>Whether a new VM is being made from it.</summary>
    public async Task<bool> IsMadeFromSnapshotAsync(string snapshotId) =>
        _useMongoDB && await VmsCollection!.Find(
            Builders<VirtualMachine>.Filter.Eq("FromSnapshot.SnapshotId", snapshotId) &
            Builders<VirtualMachine>.Filter.Eq(vm => vm.Status, VmStatus.Provisioning)).AnyAsync();

    public Task AddSnapshotAsync(VmSnapshot snapshot) => SnapshotsCollection!.InsertOneAsync(snapshot);

    /// <summary>False if its owner deleted it meanwhile: then it stays deleted.</summary>
    /// <param name="chargedUntil">Only if this is still until when the stored one is charged for.</param>
    public async Task<bool> SaveSnapshotAsync(VmSnapshot snapshot, DateTime? chargedUntil = null) =>
        (await SnapshotsCollection!.ReplaceOneAsync(
            s => s.Id == snapshot.Id && s.State != VmSnapshotState.Deleted && (chargedUntil == null || s.ChargedUntil == chargedUntil),
            snapshot)).MatchedCount == 1;

    /// <summary>
    /// Get all active VMs - returns in-memory collection (fast)
    /// </summary>
    public IEnumerable<VirtualMachine> GetActiveVMs()
    {
        return ActiveVMs.Values;
    }

    /// <summary>
    /// Get VMs by owner - queries in-memory collection (fast)
    /// </summary>
    public async Task<List<VirtualMachine>> GetVmsByUserAsync(string ownerId)
    {
        return ActiveVMs.Values
            .Where(vm => vm.OwnerId == ownerId)
            .ToList();
    }

    /// <summary>
    /// Get VMs by owner - queries MongoDB (may include stopped VMs)
    /// </summary>
    public async Task<List<VirtualMachine>> GetVmsByUserAsync(string ownerId, VmStatus statusFilter)
    {
        return await VmsCollection!
            .Find(vm => vm.OwnerId == ownerId && vm.Status == statusFilter)
            .ToListAsync();
    }

    // Solutions are always read from the database: nothing needs them often.

    public async Task<List<Solution>> GetSolutionsAsync(string ownerId) =>
        _useMongoDB
            ? await SolutionsCollection!.Find(s => s.OwnerId == ownerId).SortBy(s => s.CreatedAt).ToListAsync()
            : [];

    public async Task<Solution?> GetSolutionAsync(string id, string ownerId) =>
        _useMongoDB
            ? await SolutionsCollection!.Find(s => s.Id == id && s.OwnerId == ownerId).FirstOrDefaultAsync()
            : null;

    /// <summary>Its owner's solutions that have this VM.</summary>
    public async Task<List<Solution>> GetSolutionsWithVmAsync(string ownerId, string vmId) =>
        (await GetSolutionsAsync(ownerId)).Where(s => s.Parts.Any(p => p.VmId == vmId)).ToList();

    /// <summary>All applied private connections, of all owners.</summary>
    public async Task<List<(string OwnerId, AppliedLine Line)>> GetLinesInForceAsync() =>
        _useMongoDB
            ? (await SolutionsCollection!.Find(Builders<Solution>.Filter.Exists("LinesInForce.0")).ToListAsync())
                .SelectMany(s => s.LinesInForce.Select(line => (s.OwnerId, line))).Distinct().ToList()
            : [];

    /// <summary>The VM is now as a solution wanted it, so nothing of that is left to be done there.</summary>
    public async Task ClearMetChangesAsync(VirtualMachine vm)
    {
        if (vm.OwnerId == null) return;
        foreach (var solution in await GetSolutionsWithVmAsync(vm.OwnerId, vm.Id))
        {
            var part = solution.Parts.First(p => p.VmId == vm.Id);
            if (part.Change?.IsMetBy(vm.Spec) != true) continue;
            part.Change = null;
            // If its owner changes it right now, their version counts. A change that is met does no harm.
            await ReplaceSolutionAsync(solution);
        }
    }

    public Task AddSolutionAsync(Solution solution) => SolutionsCollection!.InsertOneAsync(solution);

    /// <summary>Saves it as the next revision. False if it was changed meanwhile, or is gone.</summary>
    public async Task<bool> ReplaceSolutionAsync(Solution solution)
    {
        var seen = solution.Revision++;
        solution.UpdatedAt = DateTime.UtcNow;
        var result = await SolutionsCollection!.ReplaceOneAsync(
            s => s.Id == solution.Id && s.OwnerId == solution.OwnerId && s.Revision == seen, solution);
        return result.MatchedCount == 1;
    }

    public async Task<bool> DeleteSolutionAsync(string id, string ownerId) =>
        _useMongoDB && (await SolutionsCollection!.DeleteOneAsync(s => s.Id == id && s.OwnerId == ownerId)).DeletedCount == 1;

    /// <summary>What statistics call a VM. Deleted VMs included.</summary>
    public sealed record VmLabel(string Name, string? TemplateId, string? TemplateName);

    public async Task<Dictionary<string, VmLabel>> GetVmLabelsAsync(IEnumerable<string> vmIds)
    {
        if (!_useMongoDB) return new();

        var ids = vmIds.Distinct().ToList();
        var vms = await VmsCollection!
            .Find(vm => ids.Contains(vm.Id))
            .Project(vm => new { vm.Id, vm.Name, vm.TemplateId, vm.TemplateName })
            .ToListAsync();
        return vms.ToDictionary(v => v.Id, v => new VmLabel(v.Name, v.TemplateId, v.TemplateName));
    }

    /// <summary>
    /// Get all VMs by node, excluding deleted.
    /// </summary>

    public async Task<List<VirtualMachine>> GetVmsByNodeAsync(string nodeId)
    {
        return await VmsCollection!
            .Find(vm => vm.NodeId == nodeId && vm.Status != VmStatus.Deleted)
            .ToListAsync();
    }

    // ════════════════════════════════════════════════════════════════════════
    // Manifest persistence (BlockStore lazysync state)
    // ════════════════════════════════════════════════════════════════════════

    /// <summary>
    /// Get a manifest record by VM ID. Returns null if not found.
    /// </summary>
    public async Task<ManifestRecord?> GetManifestAsync(string vmId)
    {
        if (!_useMongoDB) return null;

        try
        {
            return await ManifestsCollection!
                .Find(m => m.VmId == vmId)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get manifest for VM {VmId}", vmId);
            return null;
        }
    }

    /// <summary>Only the version numbers, because a manifest names every block of a disk.</summary>
    public async Task<CopyVersions?> GetCopyVersionsAsync(string vmId)
    {
        if (!_useMongoDB) return null;

        try
        {
            return await ManifestsCollection!
                .Find(m => m.VmId == vmId && m.Version > 0)
                .Project(m => new CopyVersions(m.Version, m.RegisteredAt, m.ConfirmedVersion))
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get the copy versions of VM {VmId}", vmId);
            return null;
        }
    }

    /// <summary>
    /// Upsert a manifest record (insert or replace by VmId).
    /// </summary>
    public async Task SaveManifestAsync(ManifestRecord manifest)
    {
        if (!_useMongoDB) return;

        try
        {
            await RetryMongoOperationAsync(async () =>
            {
                await ManifestsCollection!.ReplaceOneAsync(
                    m => m.VmId == manifest.VmId,
                    manifest,
                    new ReplaceOptions { IsUpsert = true });
            }, $"SaveManifest:{manifest.VmId}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save manifest for VM {VmId}", manifest.VmId);
        }
    }

    /// <summary>
    /// Save only what belongs to the current version of a manifest. The confirmed version is
    /// written by others at the same time (<see cref="SaveManifestConfirmationAsync"/>), and
    /// neither may undo what the other wrote.
    /// </summary>
    public Task SaveManifestVersionAsync(ManifestRecord m) => UpdateManifestAsync(m, Builders<ManifestRecord>.Update
        .Set(x => x.RootCid, m.RootCid)
        .Set(x => x.Version, m.Version)
        .Set(x => x.ChangedBlockCids, m.ChangedBlockCids)
        .Set(x => x.CumulativeBlockCids, m.CumulativeBlockCids)
        .Set(x => x.CurrentChunkMap, m.CurrentChunkMap)
        .Set(x => x.BlockCount, m.BlockCount)
        .Set(x => x.TotalBytes, m.TotalBytes)
        .Set(x => x.Readers, m.Readers)
        .Set(x => x.ReadersSince, m.ReadersSince)
        .Set(x => x.RegisteredAt, m.RegisteredAt));

    /// <summary>Save only which version of a manifest is confirmed.</summary>
    public Task SaveManifestConfirmationAsync(ManifestRecord m) => UpdateManifestAsync(m, Builders<ManifestRecord>.Update
        .Set(x => x.ConfirmedVersion, m.ConfirmedVersion)
        .Set(x => x.ConfirmedRootCid, m.ConfirmedRootCid)
        .Set(x => x.ConfirmedChunkMap, m.ConfirmedChunkMap)
        .Set(x => x.ConfirmedByStores, m.ConfirmedByStores));

    private async Task UpdateManifestAsync(ManifestRecord manifest, UpdateDefinition<ManifestRecord> update)
    {
        if (!_useMongoDB) return;

        try
        {
            await RetryMongoOperationAsync(async () =>
            {
                await ManifestsCollection!.UpdateOneAsync(
                    m => m.VmId == manifest.VmId,
                    update
                        .SetOnInsert(m => m.BlockSizeKb, manifest.BlockSizeKb)
                        .SetOnInsert(m => m.ManifestType, manifest.ManifestType)
                        .SetOnInsert(m => m.ReplicationFactor, manifest.ReplicationFactor),
                    new UpdateOptions { IsUpsert = true });
            }, $"UpdateManifest:{manifest.VmId}");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update manifest for VM {VmId}", manifest.VmId);
        }
    }

    /// <summary>
    /// Delete a manifest record by VM ID (called when VM is deleted).
    /// </summary>
    public async Task DeleteManifestAsync(string vmId)
    {
        if (!_useMongoDB) return;

        try
        {
            await ManifestsCollection!.DeleteOneAsync(m => m.VmId == vmId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete manifest for VM {VmId}", vmId);
        }
    }

    /// <summary>
    /// The VMs whose copies LazysyncManager checks. Ids only: a manifest lists every block of a disk.
    /// </summary>
    public async Task<List<string>> GetReplicatedManifestVmIdsAsync()
    {
        if (!_useMongoDB) return [];

        try
        {
            return await ManifestsCollection!
                .Find(m => m.ReplicationFactor > 0)
                .Project(m => m.VmId)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list replicated manifests");
            return [];
        }
    }

    /// <summary>
    /// Get all manifest records (for network stats).
    /// </summary>
    public async Task<long> GetManifestCountAsync()
    {
        if (!_useMongoDB) return 0;

        try
        {
            return await ManifestsCollection!.CountDocumentsAsync(FilterDefinition<ManifestRecord>.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count manifests");
            return 0;
        }
    }

    /// <summary>
    /// Adds a line to a VM's log about something done to it, on the VM as it is saved now.
    /// </summary>
    public async Task LogVmActivityAsync(string vmId, string text, string source = "user")
    {
        if (await GetVmAsync(vmId) is not { } vm) return;
        vm.LogMessage(text, source: source);
        await SaveVmAsync(vm);
    }

    /// <summary>
    /// Save VM - writes to MongoDB and updates hot cache if active
    /// </summary>
    public async Task SaveVmAsync(VirtualMachine vm)
    {
        // Determine if VM is "hot" (active). So is one that is off because it is being moved or
        // changed: of a VM in memory there is only one object. Read from the database, a heartbeat
        // and VmMover each had their own copy, and the older one undid what the newer one said.
        var isActive = (vm.Move != null || vm.Upgrade != null) && vm.Status != VmStatus.Deleted ||
                      vm.Status == VmStatus.Running ||
                      vm.Status == VmStatus.Scheduling ||
                      vm.Status == VmStatus.Provisioning ||
                      vm.Status == VmStatus.Stopping;

        if (isActive)
        {
            // Hot VM - keep in memory
            ActiveVMs[vm.Id] = vm;
        }
        else
        {
            // Cold VM (Stopped/Error/Deleted) - remove from memory
            ActiveVMs.TryRemove(vm.Id, out _);
        }

        // Always persist to MongoDB
        if (_useMongoDB)
        {
            await RetryMongoOperationAsync(async () =>
            {
                try
                {
                    await VmsCollection!.ReplaceOneAsync(UnlessDeleted(vm), vm, new ReplaceOptions { IsUpsert = true });
                }
                catch (MongoWriteException ex) when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
                {
                    ActiveVMs.TryRemove(vm.Id, out _);
                    _logger.LogInformation(
                        "VM {VmId} was deleted meanwhile; a late change ({Status}) is dropped", vm.Id, vm.Status);
                }
            }, $"persist VM {vm.Id}");
        }
    }

    /// <summary>
    /// The stored VM, unless it is Deleted: that is final, so whoever still holds an older copy
    /// (a heartbeat, say) must not bring the VM back. With upsert, a deleted VM then fails as
    /// a duplicate key.
    /// </summary>
    private static FilterDefinition<VirtualMachine> UnlessDeleted(VirtualMachine vm)
    {
        var filter = Builders<VirtualMachine>.Filter;
        return vm.Status == VmStatus.Deleted
            ? filter.Eq(v => v.Id, vm.Id)
            : filter.Eq(v => v.Id, vm.Id) & filter.Ne(v => v.Status, VmStatus.Deleted);
    }

    /// <summary>
    /// Save or update a user (write-through to MongoDB)
    /// </summary>
    public async Task SaveUserAsync(User user)
    {
        Users[user.Id] = user;

        if (_useMongoDB)
        {
            await RetryMongoOperationAsync(async () =>
            {
                await UsersCollection!.ReplaceOneAsync(
                    u => u.Id == user.Id,
                    user,
                    new ReplaceOptions { IsUpsert = true });
            }, $"persist user {user.Id}");
        }
    }

    /// <summary>
    /// Save an event (append-only to MongoDB)
    /// </summary>
    public async Task SaveEventAsync(OrchestratorEvent evt)
    {
        EventHistory.Enqueue(evt);

        // Keep history bounded in memory
        while (EventHistory.Count > MaxEventHistory)
        {
            EventHistory.TryDequeue(out _);
        }

        if (_useMongoDB)
        {
            await RetryMongoOperationAsync(async () =>
            {
                await EventsCollection!.InsertOneAsync(evt);
            }, $"persist event {evt.Id}", maxRetries: 2); // Events are less critical
        }
    }

    /// <summary>
    /// Bulk sync all in-memory state to MongoDB (for background sync service)
    /// </summary>
    public async Task SyncAllToMongoDBAsync()
    {
        if (!_useMongoDB) return;

        _logger.LogDebug("Starting full sync to MongoDB...");
        var startTime = DateTime.UtcNow;
        var syncResults = new
        {
            NodesSuccess = 0,
            NodesFailed = 0,
            VmsSuccess = 0,
            VmsFailed = 0,
            UsersSuccess = 0,
            UsersFailed = 0
        };

        try
        {
            // Sync nodes - bulk operation is safe here
            try
            {
                var nodeUpdates = ActiveNodes.Values.Select(node =>
                    new ReplaceOneModel<Node>(
                        Builders<Node>.Filter.Eq(n => n.Id, node.Id),
                        node)
                    {
                        IsUpsert = true
                    }).ToList();

                if (nodeUpdates.Any())
                {
                    var result = await NodesCollection!.BulkWriteAsync(nodeUpdates,
                        new BulkWriteOptions { IsOrdered = false });
                    syncResults = syncResults with { NodesSuccess = (int)result.ModifiedCount + (int)result.InsertedCount };
                }
            }
            catch (MongoBulkWriteException ex)
            {
                syncResults = syncResults with { NodesFailed = ex.WriteErrors.Count };
                _logger.LogWarning(ex, "Partial failure syncing nodes: {FailedCount} errors",
                    ex.WriteErrors.Count);
            }

            // Sync VMs - bulk operation is safe here
            try
            {
                var vmUpdates = ActiveVMs.Values.Select(vm =>
                    new ReplaceOneModel<VirtualMachine>(UnlessDeleted(vm), vm)
                    {
                        IsUpsert = true
                    }).ToList();

                if (vmUpdates.Any())
                {
                    var result = await VmsCollection!.BulkWriteAsync(vmUpdates,
                        new BulkWriteOptions { IsOrdered = false });
                    syncResults = syncResults with { VmsSuccess = (int)result.ModifiedCount + (int)result.InsertedCount };
                }
            }
            catch (MongoBulkWriteException ex)
            {
                syncResults = syncResults with { VmsFailed = ex.WriteErrors.Count };
                _logger.LogWarning(ex, "Partial failure syncing VMs: {FailedCount} errors",
                    ex.WriteErrors.Count);
            }

            // Sync users - INDIVIDUAL OPERATIONS to avoid bulk write constraint violations
            // This is necessary because even with sparse indexes, bulk operations can fail
            // if there are transient constraint violations or replication lag
            var usersList = Users.Values.ToList();
            foreach (var user in usersList)
            {
                try
                {
                    await UsersCollection!.ReplaceOneAsync(
                        u => u.Id == user.Id,
                        user,
                        new ReplaceOptions { IsUpsert = true });

                    syncResults = syncResults with { UsersSuccess = syncResults.UsersSuccess + 1 };
                }
                catch (MongoWriteException ex) when (ex.WriteError.Code == 11000)
                {
                    // Duplicate key error - log details
                    syncResults = syncResults with { UsersFailed = syncResults.UsersFailed + 1 };

                    if (ex.WriteError.Message.Contains("idx_wallet"))
                    {
                        _logger.LogWarning(
                            "User {UserId} ({Wallet}) sync failed due to wallet index constraint. " +
                            "This indicates a duplicate wallet address in memory vs database.",
                            user.Id, user.WalletAddress);
                    }
                    else
                    {
                        _logger.LogWarning(ex,
                            "User {UserId} ({Wallet}) sync failed with duplicate key error: {Error}",
                            user.Id, user.WalletAddress, ex.WriteError.Message);
                    }
                }
                catch (Exception ex)
                {
                    syncResults = syncResults with { UsersFailed = syncResults.UsersFailed + 1 };
                    _logger.LogError(ex,
                        "Failed to sync user {UserId} ({Wallet})",
                        user.Id, user.WalletAddress);
                }
            }

            var elapsed = (DateTime.UtcNow - startTime).TotalMilliseconds;

            if (syncResults.NodesFailed > 0 || syncResults.VmsFailed > 0 || syncResults.UsersFailed > 0)
            {
                _logger.LogWarning(
                    "Full sync completed with errors in {Elapsed}ms. " +
                    "Nodes: {NodesOk}/{NodesTotal} | VMs: {VmsOk}/{VmsTotal} | Users: {UsersOk}/{UsersTotal}",
                    elapsed,
                    syncResults.NodesSuccess, ActiveNodes.Count,
                    syncResults.VmsSuccess, ActiveVMs.Count,
                    syncResults.UsersSuccess, Users.Count);
            }
            else
            {
                _logger.LogDebug(
                    "Full sync completed successfully in {Elapsed}ms. " +
                    "Nodes: {Nodes} | VMs: {Vms} | Users: {Users}",
                    elapsed,
                    syncResults.NodesSuccess,
                    syncResults.VmsSuccess,
                    syncResults.UsersSuccess);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Critical failure during MongoDB sync");
            throw;
        }
    }

    /// <summary>
    /// Get system statistics
    /// </summary>

    public async Task<SystemStats> GetSystemStatsAsync()
    {
        var nodes = ActiveNodes.Values.ToList();
        var onlineNodes = nodes.Where(n => n.Status == NodeStatus.Online).ToList();
        var vms = GetActiveVMs().ToList();

        // ========================================
        // RESOURCE USAGE FROM NODE UsedResources (heartbeat ground truth)
        // Includes system VMs + tenant VMs — no blind spots.
        // See docs/RESOURCE-ALLOCATION.md §8.3.
        // ========================================
        var totalComputePoints = onlineNodes.Sum(n => n.TotalResources.ComputePoints);
        var actualUsedPoints = onlineNodes.Sum(n => n.UsedResources.ComputePoints);
        var actualReservedPoints = onlineNodes.Sum(n => n.ReservedResources.ComputePoints);

        var actualUsedMemory = onlineNodes.Sum(n => n.UsedResources.MemoryBytes);
        var actualReservedMemory = onlineNodes.Sum(n => n.ReservedResources.MemoryBytes);

        var actualUsedStorage = onlineNodes.Sum(n => n.UsedResources.StorageBytes);
        var actualReservedStorage = onlineNodes.Sum(n => n.ReservedResources.StorageBytes);

        var stats = new SystemStats
        {
            TotalNodes = nodes.Count,
            TotalCpuCores = onlineNodes.Sum(n => n.HardwareInventory.Cpu.PhysicalCores),
            OnlineNodes = onlineNodes.Count,
            OfflineNodes = nodes.Count(n => n.Status == NodeStatus.Offline),
            MaintenanceNodes = nodes.Count(n => n.Status == NodeStatus.Maintenance),

            TotalVms = vms.Count,
            RunningVms = vms.Count(v => v.Status == VmStatus.Running),
            PendingVms = vms.Count(v => v.Status == VmStatus.Pending),
            StoppedVms = vms.Count(v => v.Status == VmStatus.Stopped),

            // ========================================
            // POINT-BASED CPU STATISTICS (from node UsedResources)
            // ========================================
            TotalComputePoints = totalComputePoints,
            UsedComputePoints = actualUsedPoints,
            AvailableComputePoints = Math.Max(0, totalComputePoints - actualUsedPoints),

            // ========================================
            // MEMORY & STORAGE STATISTICS (from node UsedResources)
            // ========================================
            TotalMemoryBytes = onlineNodes.Sum(n => n.TotalResources.MemoryBytes),
            UsedMemoryBytes = actualUsedMemory,
            AvailableMemoryBytes = (onlineNodes.Sum(n => n.TotalResources.MemoryBytes) - actualUsedMemory - actualReservedMemory),

            TotalStorageBytes = onlineNodes.Sum(n => n.TotalResources.StorageBytes),
            UsedStorageBytes = actualUsedStorage,
            AvailableStorageBytes = (onlineNodes.Sum(n => n.TotalResources.StorageBytes) - actualUsedStorage - actualReservedStorage),
        };

        // Calculate utilization percentages
        stats.ComputePointUtilizationPercent = stats.TotalComputePoints > 0
            ? (double)stats.UsedComputePoints / stats.TotalComputePoints * 100
            : 0;

        stats.MemoryUtilizationPercent = stats.TotalMemoryBytes > 0
            ? (double)stats.UsedMemoryBytes / stats.TotalMemoryBytes * 100
            : 0;

        stats.StorageUtilizationPercent = stats.TotalStorageBytes > 0
            ? (double)stats.UsedStorageBytes / stats.TotalStorageBytes * 100
            : 0;

        return stats;
    }

    /// <summary>
    /// Retry MongoDB operations with exponential backoff
    /// </summary>
    private async Task RetryMongoOperationAsync(
        Func<Task> operation,
        string operationName,
        int maxRetries = 3)
    {
        for (int i = 0; i < maxRetries; i++)
        {
            try
            {
                await operation();
                return;
            }
            catch (Exception ex)
            {
                if (i == maxRetries - 1)
                {
                    _logger.LogError(ex, "Failed to {Operation} after {Retries} retries",
                        operationName, maxRetries);
                    throw;
                }

                var delay = TimeSpan.FromMilliseconds(100 * Math.Pow(2, i));
                _logger.LogWarning(ex, "Failed to {Operation}, retrying in {Delay}ms...",
                    operationName, delay.TotalMilliseconds);
                await Task.Delay(delay);
            }
        }
    }

    // =====================================================
    // Pending Commands Queue Management
    // =====================================================

    // <summary>
    /// Add a command to node's pending queue
    /// Automatically tracks acknowledgment if RequiresAck=true
    /// </summary>
    public void AddPendingCommand(string nodeId, NodeCommand command)
    {
        if (!PendingCommands.TryGetValue(nodeId, out var queue))
        {
            queue = new ConcurrentQueue<NodeCommand>();
            PendingCommands[nodeId] = queue;
        }

        queue.Enqueue(command);

        // Automatic acknowledgment tracking - store FULL command
        if (command.RequiresAck && !string.IsNullOrEmpty(command.TargetResourceId))
        {
            PendingCommandAcks[command.CommandId] = command;  // ← Store full object!

            _logger.LogDebug(
                "Command {CommandId} ({Type}) queued for node {NodeId} - tracking ack for resource {ResourceId}",
                command.CommandId, command.Type, nodeId, command.TargetResourceId);
        }
        else if (command.RequiresAck)
        {
            _logger.LogWarning(
                "Command {CommandId} requires ack but has no TargetResourceId - cannot track!",
                command.CommandId);
        }
    }

    /// <summary>
    /// Get all commands waiting for acknowledgment
    /// </summary>
    public IReadOnlyCollection<NodeCommand> GetPendingAcks()
    {
        return PendingCommandAcks.Values.ToList();
    }

    /// <summary>
    /// Register a command for tracking.
    /// Call this when issuing any command that needs acknowledgement.
    /// </summary>
    public void RegisterCommand(string commandId, string vmId, string nodeId, NodeCommandType commandType)
    {
        var registration = new CommandRegistration(
            commandId,
            vmId,
            nodeId,
            commandType,
            DateTime.UtcNow
        );

        CommandRegistry[commandId] = registration;

        _logger.LogDebug(
            "Registered command {CommandId} for VM {VmId} on node {NodeId} (type: {Type})",
            commandId, vmId, nodeId, commandType);
    }

    /// <summary>
    /// Try to get and remove a command registration.
    /// Returns true if found and removed.
    /// </summary>
    public bool TryCompleteCommand(string commandId, out CommandRegistration? registration)
    {
        var result = CommandRegistry.TryRemove(commandId, out registration);

        if (result)
        {
            _logger.LogDebug(
                "Completed command {CommandId} for VM {VmId}",
                commandId, registration!.VmId);
        }

        return result;
    }

    /// <summary>
    /// Record that an AllocatePort command was acknowledged as failed, so a waiting caller
    /// can fail fast with the reason instead of polling until its timeout. Only AllocatePort
    /// failures are recorded (the only command type with a waiter), and the waiter consumes
    /// the entry on read, so this does not grow unbounded.
    /// </summary>
    public void RecordAllocatePortFailure(string commandId, string? error)
    {
        // Opportunistic prune: bound memory in the edge case where a failure outlives its
        // waiter (e.g. the acknowledgement arrives after the 30s waiter already returned).
        if (!_allocatePortFailures.IsEmpty)
        {
            var cutoff = DateTime.UtcNow - AllocatePortFailureTtl;
            foreach (var kvp in _allocatePortFailures)
            {
                if (kvp.Value.RecordedAt < cutoff)
                {
                    _allocatePortFailures.TryRemove(kvp.Key, out _);
                }
            }
        }

        var reason = string.IsNullOrWhiteSpace(error)
            ? "node reported failure but gave no reason"
            : error!;
        _allocatePortFailures[commandId] = (DateTime.UtcNow, reason);
    }

    /// <summary>
    /// Consume a recorded AllocatePort failure for the given command, if present.
    /// Removes it on read. Returns true and the reason when a failure was recorded.
    /// </summary>
    public bool TryConsumeAllocatePortFailure(string commandId, out string? error)
    {
        if (_allocatePortFailures.TryRemove(commandId, out var entry))
        {
            error = entry.Error;
            return true;
        }

        error = null;
        return false;
    }

    /// <summary>
    /// Check if node has pending commands without removing them
    /// Used by hybrid push-pull to determine if queue is empty
    /// </summary>
    public bool HasPendingCommands(string nodeId)
    {
        return PendingCommands.TryGetValue(nodeId, out var queue) && !queue.IsEmpty;
    }

    public List<NodeCommand> GetAndClearPendingCommands(string nodeId)
    {
        if (!PendingCommands.TryRemove(nodeId, out var queue))
        {
            return new List<NodeCommand>();
        }

        var commands = new List<NodeCommand>();
        while (queue.TryDequeue(out var cmd))
        {
            commands.Add(cmd);
        }

        return commands;
    }

    // =====================================================
    // Default Data Seeding
    // =====================================================

    private void SeedDefaultData()
    {
        // ════════════════════════════════════════════════════════════════
        // Platform image registry — single source of truth.
        //
        // Each entry carries display metadata (Name, OsFamily, etc.) and
        // per-arch (URL, SHA256) under ByArchitecture. Both are consulted
        // by the same lookup path; they cannot diverge.
        //
        // The BlockStore uses "debian-12"; relay and DHT use our own small
        // image, "system-vm-…". What makes a VM a relay or a DHT is in
        // its template, not in the image (SystemVmRoleMap.ToBaseImageId).
        //
        // SHA256 ROLLOUT: hashes are empty in the initial seed; the node
        // computes on first download and reports back via heartbeat
        // (SyncVmStateFromHeartbeatAsync adopts). Populate hashes by
        // editing this seed and dropping the `images` Mongo collection.
        // See BASE_IMAGE_DESIGN.md §4.6 and §7.
        //
        // URL pinning: prefer versioned dated builds over "latest"/"current"
        // tags. Ubuntu moves older dated builds to cloud-images-archive, over
        // plain http, which nodes do not follow from https: bump the Ubuntu
        // pins before that happens (the network lab's tenant VM check fails
        // when it has). Hashes come from the release's SHA256SUMS. Bumping a URL requires bumping the SHA256 in the same PR
        // (or clearing it to opt back into permissive download-and-record).
        // ════════════════════════════════════════════════════════════════
        var images = new[]
        {
            new VmImage
            {
                Id = "ubuntu-24.04",
                Name = "Ubuntu 24.04 LTS",
                Description = "Ubuntu Noble Numbat — Long Term Support",
                OsFamily = "linux",
                OsName = "ubuntu",
                Version = "24.04",
                SizeGb = 4,
                IsPublic = true,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://cloud-images.ubuntu.com/releases/noble/release-20261213/ubuntu-24.04-server-cloudimg-amd64.img",
                        "ce8aacfc51dca2628edf87901336f21d0443bb9961d8523e727f33d76c2c77e2"),
                    ["arm64"] = new(
                        "https://cloud-images.ubuntu.com/releases/noble/release-20261213/ubuntu-24.04-server-cloudimg-arm64.img",
                        "ea34206e23c020547e9545654f3ac9369bfd6e02b5d29e0686b143a14cbe73a7"),
                },
            },
            new VmImage
            {
                Id = "ubuntu-22.04",
                Name = "Ubuntu 22.04 LTS",
                Description = "Ubuntu Jammy Jellyfish — Long Term Support",
                OsFamily = "linux",
                OsName = "ubuntu",
                Version = "22.04",
                SizeGb = 3,
                IsPublic = true,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://cloud-images.ubuntu.com/releases/jammy/release-20261213/ubuntu-22.04-server-cloudimg-amd64.img",
                        "3b788f8261b332ecda073aae2d3eed458b54a824479c045a4902bc4861932143"),
                    ["arm64"] = new(
                        "https://cloud-images.ubuntu.com/releases/jammy/release-20261213/ubuntu-22.04-server-cloudimg-arm64.img",
                        "da58081ede3524e4807735659f93c34e5ca15a329a382f720bbc4ea0b7d3b0fb"),
                },
            },
            new VmImage
            {
                Id = "debian-12",
                Name = "Debian 12 (Bookworm)",
                Description = "Debian Bookworm — Stable Release. Also the base for system VMs (Relay, BlockStore).",
                OsFamily = "linux",
                OsName = "debian",
                Version = "12",
                SizeGb = 3,
                IsPublic = true,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://cloud.debian.org/images/cloud/bookworm/20260518-2482/debian-12-generic-amd64-20260518-2482.qcow2",
                        "5ed2aa781af2e9a3d686f34cc0c9d0a19fcdcc022afa032d840b522020884e0f"),
                    ["arm64"] = new(
                        "https://cloud.debian.org/images/cloud/bookworm/20260518-2482/debian-12-generic-arm64-20260518-2482.qcow2",
                        ""),
                },
            },
            // From DeCloud.Builds (system-vms/image), built and tested by its
            // system-vm-image workflow. The version is in the ID because saved
            // images are not updated from this list: a new release is a new ID.
            new VmImage
            {
                Id = "system-vm-1.2.2",
                Name = "DeCloud System VM",
                Description = "Small Linux for system VMs that run a single program (relay, DHT, BlockStore)",
                OsFamily = "linux",
                OsName = "decloud",
                Version = "1.2.2",
                SizeGb = 2,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://github.com/bekirmfr/DeCloud.Builds/releases/download/images%2Fv1.2.2/system-vm-amd64.qcow2",
                        "5c3691a2d9a3740fb41c575c241b22ef5a4bb9b06f606dca33c504696f9a57b4"),
                },
            },
            // For VMs made before 1.2.2.
            new VmImage
            {
                Id = "system-vm-1.2.1",
                Name = "DeCloud System VM",
                Description = "Small Linux for system VMs that run a single program (relay, DHT, BlockStore)",
                OsFamily = "linux",
                OsName = "decloud",
                Version = "1.2.1",
                SizeGb = 2,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://github.com/bekirmfr/DeCloud.Builds/releases/download/images%2Fv1.2.1/system-vm-amd64.qcow2",
                        "309caa8dccbb9a740eb4583407e50c5eda84722b30aea1f9ebe4f177729a99a5"),
                },
            },
            // For relay and DHT VMs made before 1.2.1.
            new VmImage
            {
                Id = "system-vm-1.1.0",
                Name = "DeCloud System VM",
                Description = "Small Linux for system VMs that run a single program (relay, DHT)",
                OsFamily = "linux",
                OsName = "decloud",
                Version = "1.1.0",
                SizeGb = 2,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://github.com/bekirmfr/DeCloud.Builds/releases/download/images%2Fv1.1.0/system-vm-amd64.qcow2",
                        "4cdf77e707e7b63bb74f1a91d162868a6991165559308235e9bc2a9478d3c841"),
                },
            },
            // For DHT VMs made before 1.1.0.
            new VmImage
            {
                Id = "system-vm-1.0.0",
                Name = "DeCloud System VM",
                Description = "Small Linux for system VMs that run a single program (DHT)",
                OsFamily = "linux",
                OsName = "decloud",
                Version = "1.0.0",
                SizeGb = 2,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://github.com/bekirmfr/DeCloud.Builds/releases/download/images%2Fv1.0.0/system-vm-amd64.qcow2",
                        "758ad94ed3af950a5aa868bf973b5b02fa12496697ef9ca501bb0b648f15828b"),
                },
            },
            new VmImage
            {
                Id = "fedora-45",
                Name = "Fedora 45",
                Description = "Fedora 45 Cloud Base Generic",
                OsFamily = "linux",
                OsName = "fedora",
                Version = "45",
                SizeGb = 5,
                IsPublic = true,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://download.fedoraproject.org/pub/fedora/linux/releases/45/Cloud/x86_64/images/Fedora-Cloud-Base-Generic-45-1.4.x86_64.qcow2",
                        "50bdc5e70f6a24f540932d15411c1c6ae9fcfa40fb990d876d83c5cc823b2ad0"),
                    ["arm64"] = new(
                        "https://download.fedoraproject.org/pub/fedora/linux/releases/45/Cloud/aarch64/images/Fedora-Cloud-Base-Generic-45-1.4.aarch64.qcow2",
                        "1632acc8bc14d45b6c9596a0acc71b070d3748d1abdcf1a519be5c983bb0286c"),
                },
            },
            // No longer offered (no security updates), kept for VMs made with it.
            new VmImage
            {
                Id = "fedora-40",
                Name = "Fedora 40",
                Description = "Fedora 40 Cloud Base Generic",
                OsFamily = "linux",
                OsName = "fedora",
                Version = "40",
                SizeGb = 5,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://download.fedoraproject.org/pub/fedora/linux/releases/40/Cloud/x86_64/images/Fedora-Cloud-Base-Generic.x86_64-40-1.14.qcow2",
                        ""),
                    ["arm64"] = new(
                        "https://download.fedoraproject.org/pub/fedora/linux/releases/40/Cloud/aarch64/images/Fedora-Cloud-Base-Generic-40-1.14.aarch64.qcow2",
                        ""),
                },
            },
            new VmImage
            {
                Id = "alpine-3.25",
                Name = "Alpine Linux 3.25",
                Description = "Alpine Linux 3.25 cloud-init image — small footprint (~160 MB)",
                OsFamily = "linux",
                OsName = "alpine",
                Version = "3.25",
                SizeGb = 1,
                IsPublic = true,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/cloud/alpine-3.25.1-x86_64-cloudinit-r0.qcow2",
                        "d4b629ff291d20b96d4d8a2bd136bdd355faee3e48fe4352926f68c2a8503c58"),
                    ["arm64"] = new(
                        "https://dl-cdn.alpinelinux.org/alpine/v3.25/releases/cloud/alpine-3.25.1-aarch64-cloudinit-r0.qcow2",
                        "14f19b593d903232e40f874d28fe63b4f32b726f1ac9ac92887b97c94b00e612"),
                },
            },
            // No longer offered (no security updates), kept for VMs made with it.
            new VmImage
            {
                Id = "alpine-3.19",
                Name = "Alpine Linux 3.19",
                Description = "Alpine Linux 3.19 NoCloud cloud-init image — small footprint (~50 MB)",
                OsFamily = "linux",
                OsName = "alpine",
                Version = "3.19",
                SizeGb = 1,
                IsPublic = false,
                CreatedAt = DateTime.UtcNow,
                ByArchitecture = new()
                {
                    ["amd64"] = new(
                        "https://dl-cdn.alpinelinux.org/alpine/v3.19/releases/cloud/nocloud_alpine-3.19.1-x86_64-bios-cloudinit-r0.qcow2",
                        ""),
                    ["arm64"] = new(
                        "https://dl-cdn.alpinelinux.org/alpine/v3.19/releases/cloud/nocloud_alpine-3.19.1-aarch64-uefi-cloudinit-r0.qcow2",
                        ""),
                },
            },
        };

        foreach (var image in images)
        {
            Images.TryAdd(image.Id, image);
        }

        // VmPricingTier seed data removed — the tier-based pricing model is
        // superseded by per-resource NodePricing. PricingTiers dictionary
        // retained for now to avoid a breaking schema change; it is empty.
    }

    /// <summary>
    /// Safely creates indexes for a collection.
    /// If an index exists with different properties, it will be dropped and recreated.
    /// This prevents startup errors from index conflicts.
    /// </summary>
    private async Task<bool> TryCreateIndexesAsync<T>(
        IMongoCollection<T> collection,
        string collectionName,
        IEnumerable<CreateIndexModel<T>> indexModels)
    {
        try
        {
            // Get existing indexes
            var existingIndexes = new Dictionary<string, BsonDocument>();
            using (var cursor = await collection.Indexes.ListAsync())
            {
                var indexes = await cursor.ToListAsync();
                foreach (var index in indexes)
                {
                    var indexName = index["name"].AsString;
                    if (indexName != "_id_") // Skip default _id index
                    {
                        existingIndexes[indexName] = index;
                    }
                }
            }

            var allCreated = true;
            foreach (var indexModel in indexModels)
            {
                // One index failing must not leave the ones after it uncreated.
                try
                {
                    var indexName = indexModel.Options?.Name;
                    if (string.IsNullOrEmpty(indexName))
                    {
                        // MongoDB will auto-generate name, just create it
                        _logger.LogWarning("Index model for {Collection} has no explicit name, using auto-generated name",
                            collectionName);
                        await collection.Indexes.CreateOneAsync(indexModel);
                        continue;
                    }

                    // Check if index exists
                    if (existingIndexes.TryGetValue(indexName, out var existingIndex))
                    {
                        // Compare index properties
                        var needsRecreation = false;

                        // Check if unique constraint matches
                        var requestedUnique = indexModel.Options?.Unique ?? false;
                        var existingUnique = existingIndex.Contains("unique") && existingIndex["unique"].AsBoolean;

                        if (requestedUnique != existingUnique)
                        {
                            _logger.LogInformation(
                                "Index '{IndexName}' on {Collection} has different unique constraint (existing: {Existing}, requested: {Requested})",
                                indexName, collectionName, existingUnique, requestedUnique);
                            needsRecreation = true;
                        }

                        // Check if sparse constraint matches
                        var requestedSparse = indexModel.Options?.Sparse ?? false;
                        var existingSparse = existingIndex.Contains("sparse") && existingIndex["sparse"].AsBoolean;

                        if (requestedSparse != existingSparse)
                        {
                            _logger.LogInformation(
                                "Index '{IndexName}' on {Collection} has different sparse constraint (existing: {Existing}, requested: {Requested})",
                                indexName, collectionName, existingSparse, requestedSparse);
                            needsRecreation = true;
                        }

                        // If properties differ, drop and recreate
                        if (needsRecreation)
                        {
                            _logger.LogInformation("Dropping index '{IndexName}' on {Collection} to recreate with new properties",
                                indexName, collectionName);
                            await collection.Indexes.DropOneAsync(indexName);
                            await collection.Indexes.CreateOneAsync(indexModel);
                            _logger.LogInformation("✓ Recreated index '{IndexName}' on {Collection}",
                                indexName, collectionName);
                        }
                        else
                        {
                            _logger.LogDebug("Index '{IndexName}' on {Collection} already exists with correct properties",
                                indexName, collectionName);
                        }
                    }
                    else
                    {
                        // The same keys may already be indexed under another name (an older,
                        // auto-named index such as "SettledOnChain_1_CreatedAt_-1"). MongoDB
                        // refuses a second index on the same keys. If that one has the same
                        // unique/sparse settings it serves the same queries, so keep it;
                        // otherwise replace it, as for a same-named index above.
                        var keys = indexModel.Keys.Render(
                            collection.DocumentSerializer, collection.Settings.SerializerRegistry);
                        var sameKeys = existingIndexes.FirstOrDefault(e => e.Value["key"].Equals(keys));
                        if (sameKeys.Key != null)
                        {
                            var other = sameKeys.Value;
                            var sameOptions =
                                (indexModel.Options?.Unique ?? false) ==
                                    (other.Contains("unique") && other["unique"].AsBoolean) &&
                                (indexModel.Options?.Sparse ?? false) ==
                                    (other.Contains("sparse") && other["sparse"].AsBoolean);
                            if (sameOptions)
                            {
                                _logger.LogInformation(
                                    "Index '{IndexName}' on {Collection}: the same keys are already indexed as '{Existing}' — keeping that one",
                                    indexName, collectionName, sameKeys.Key);
                                continue;
                            }

                            _logger.LogInformation(
                                "Dropping index '{Existing}' on {Collection}: same keys as '{IndexName}' but different options",
                                sameKeys.Key, collectionName, indexName);
                            await collection.Indexes.DropOneAsync(sameKeys.Key);
                        }

                        // Index doesn't exist, create it
                        await collection.Indexes.CreateOneAsync(indexModel);
                        _logger.LogInformation("✓ Created new index '{IndexName}' on {Collection}",
                            indexName, collectionName);
                    }
                }
                catch (Exception ex)
                {
                  allCreated = false;
                  _logger.LogError(ex, "Failed to create index '{IndexName}' for collection {Collection}",
                      indexModel.Options?.Name, collectionName);
                }
            }

            return allCreated;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create indexes for collection {Collection}", collectionName);
            return false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // Template Operations (Marketplace)
    // ════════════════════════════════════════════════════════════════════════

    public async Task<VmTemplate?> GetTemplateByIdAsync(string templateId)
    {
        if (!_useMongoDB) return null;

        try
        {
            return await TemplatesCollection!
                .Find(t => t.Id == templateId)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get template by ID: {TemplateId}", templateId);
            return null;
        }
    }

    public async Task<VmTemplate?> GetTemplateBySlugAsync(string slug)
    {
        if (!_useMongoDB) return null;

        try
        {
            return await TemplatesCollection!
                .Find(t => t.Slug == slug && t.Status == TemplateStatus.Published)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get template by slug: {Slug}", slug);
            return null;
        }
    }

    public async Task<List<VmTemplate>> GetTemplatesByStatusAsync(TemplateStatus status)
    {
        if (!_useMongoDB) return new List<VmTemplate>();

        try
        {
            return await TemplatesCollection!
                .Find(t => t.Status == status)
                .SortBy(t => t.CreatedAt)   // oldest first — FIFO review queue
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get templates by status: {Status}", status);
            return new List<VmTemplate>();
        }
    }

    /// <summary>
    /// Template LISTINGS. Returns <see cref="VmTemplateSummary"/>, not the domain
    /// object: VmTemplate carries CloudInitTemplate (multi-KB YAML per template),
    /// which no listing renders and which pushed this response to ~1 MB — enough
    /// that the driver's socket read timed out mid-stream against a remote cluster.
    /// Callers needing the full template fetch one via GetTemplateByIdAsync.
    /// </summary>
    public async Task<List<VmTemplateSummary>> GetTemplatesAsync(
        string? category = null,
        bool? requiresGpu = null,
        List<string>? tags = null,
        bool featuredOnly = false,
        string sortBy = "popular",
        string? searchTerm = null,
        int? limit = null)
    {
        if (!_useMongoDB) return new List<VmTemplateSummary>();

        try
        {
            // Build filter - marketplace queries only show Public + Published templates
            var filterBuilder = Builders<VmTemplate>.Filter;
            var filters = new List<FilterDefinition<VmTemplate>>
            {
                filterBuilder.Eq(t => t.Status, TemplateStatus.Published),
                filterBuilder.Eq(t => t.Visibility, TemplateVisibility.Public)
            };

            if (!string.IsNullOrEmpty(category))
                filters.Add(filterBuilder.Eq(t => t.Category, category));

            if (requiresGpu.HasValue)
                filters.Add(filterBuilder.Eq(t => t.RequiresGpu, requiresGpu.Value));

            if (featuredOnly)
                filters.Add(filterBuilder.Eq(t => t.IsFeatured, true));

            if (tags != null && tags.Count > 0)
                filters.Add(filterBuilder.AnyIn(t => t.Tags, tags));

            if (!string.IsNullOrWhiteSpace(searchTerm))
            {
                // Case-insensitive contains across the fields the grid searches.
                // Regex.Escape is not optional: the term arrives straight off the
                // query string, so unescaped input like ".*" would match the whole
                // collection and a pathological pattern such as "(a+)+b" could pin
                // a CPU on the database (ReDoS through a public endpoint).
                var pattern = new BsonRegularExpression(Regex.Escape(searchTerm), "i");
                filters.Add(filterBuilder.Or(
                    filterBuilder.Regex(t => t.Name, pattern),
                    filterBuilder.Regex(t => t.Description, pattern),
                    // On an array field this matches when ANY tag matches.
                    filterBuilder.Regex(t => t.Tags, pattern)));
            }

            var filter = filterBuilder.And(filters);

            // Build sort
            SortDefinition<VmTemplate> sort = sortBy.ToLower() switch
            {
                "popular" => Builders<VmTemplate>.Sort.Descending(t => t.DeploymentCount),
                "newest" => Builders<VmTemplate>.Sort.Descending(t => t.CreatedAt),
                "name" => Builders<VmTemplate>.Sort.Ascending(t => t.Name),
                _ => Builders<VmTemplate>.Sort.Descending(t => t.DeploymentCount)
            };

            // The projection IS the DTO shape — the driver fetches only the
            // referenced fields, so CloudInitTemplate never leaves the database.
            // Sort before Project: sorting happens server-side on the stored
            // document, which may order by fields the summary doesn't carry.
            var find = TemplatesCollection!.Find(filter).Sort(sort);

            // Server-side, so the database stops reading once it has enough.
            // Applied in memory previously, which meant ?limit=10 still
            // transferred every published template before discarding the rest.
            if (limit is > 0) find = find.Limit(limit.Value);

            return await find
                .Project(t => new VmTemplateSummary
                {
                    Id = t.Id,
                    Slug = t.Slug,
                    Name = t.Name,
                    Description = t.Description,
                    Category = t.Category,
                    Tags = t.Tags,
                    IconUrl = t.IconUrl,

                    AuthorName = t.AuthorName,
                    IsCommunity = t.IsCommunity,
                    IsVerified = t.IsVerified,
                    IsFeatured = t.IsFeatured,

                    RequiresGpu = t.RequiresGpu,
                    RecommendedCpuCores = t.RecommendedSpec.VirtualCpuCores,
                    RecommendedMemoryBytes = t.RecommendedSpec.MemoryBytes,
                    RecommendedDiskBytes = t.RecommendedSpec.DiskBytes,

                    EstimatedCostPerHour = t.EstimatedCostPerHour,
                    PricingModel = t.PricingModel,
                    TemplatePrice = t.TemplatePrice,

                    DeploymentCount = t.DeploymentCount,
                    AverageRating = t.AverageRating,
                    TotalReviews = t.TotalReviews,
                })
                .ToListAsync();
        }
        catch (Exception ex)
        {
            // Deliberately NOT swallowed into an empty list. Returning [] made a
            // driver timeout indistinguishable from a genuinely empty marketplace:
            // the endpoint answered 200 {"success":true,"data":[]} and every client
            // rendered "no templates" for a server fault. MarketplaceController
            // already turns a throw into a 500 INTERNAL_ERROR — it simply never
            // saw one.
            _logger.LogError(ex, "Failed to get templates");
            throw;
        }
    }

    public async Task<VmTemplate> SaveTemplateAsync(VmTemplate template)
    {
        if (!_useMongoDB)
        {
            _logger.LogWarning("Cannot save template - MongoDB not configured");
            return template;
        }

        try
        {
            template.UpdatedAt = DateTime.UtcNow;

            // Before it goes live: a published version without its copy can't exist.
            if (template.Status == TemplateStatus.Published) await KeepVersionAsync(template);

            await TemplatesCollection!.ReplaceOneAsync(
                t => t.Id == template.Id,
                template,
                new ReplaceOptions { IsUpsert = true });

            _logger.LogInformation("Saved template: {TemplateName} ({TemplateId})",
                template.Name, template.Id);

            return template;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save template: {TemplateName}", template.Name);
            throw;
        }
    }

    /// <summary>Keeps a copy of what is published, unless the newest copy already is the same.</summary>
    private async Task KeepVersionAsync(VmTemplate template)
    {
        // Nodes keep their own system VMs current; customers never deploy those templates.
        if (template.AuthorId == "system" && template.Slug.StartsWith("system-")) return;

        var newest = await GetNewestTemplateVersionAsync(template.Id);
        if (newest?.HasContentOf(template) == true) return;

        // Two at the same moment: the second gets a duplicate key and fails, nothing is overwritten.
        await TemplateVersionsCollection!.InsertOneAsync(TemplateVersion.Of(template, (newest?.Number ?? 0) + 1));
    }

    public async Task<TemplateVersion?> GetNewestTemplateVersionAsync(string templateId) =>
        _useMongoDB
            ? await TemplateVersionsCollection!.Find(v => v.TemplateId == templateId)
                .SortByDescending(v => v.Number).FirstOrDefaultAsync()
            : null;

    public async Task<TemplateVersion?> GetTemplateVersionAsync(string templateId, int number)
    {
        if (!_useMongoDB) return null;
        var id = $"{templateId}:{number}";
        return await TemplateVersionsCollection!.Find(v => v.Id == id).FirstOrDefaultAsync();
    }

    /// <summary>All published versions, the newest first.</summary>
    public async Task<List<TemplateVersionSummary>> GetTemplateVersionsAsync(string templateId) =>
        _useMongoDB
            ? await TemplateVersionsCollection!.Find(v => v.TemplateId == templateId)
                .SortByDescending(v => v.Number)
                .Project(v => new TemplateVersionSummary(v.Number, v.Template.Version, v.PublishedAt))
                .ToListAsync()
            : [];

    /// <summary>What was published after this version, the oldest first.</summary>
    public async Task<List<TemplateVersion>> GetTemplateVersionsAfterAsync(string templateId, int number) =>
        _useMongoDB
            ? await TemplateVersionsCollection!.Find(v => v.TemplateId == templateId && v.Number > number)
                .SortBy(v => v.Number).ToListAsync()
            : [];

    /// <summary>Whether an earlier version with other content already has this one's name.</summary>
    public async Task<bool> IsVersionNameTakenAsync(VmTemplate template)
    {
        if (!_useMongoDB) return false;
        var templateId = template.ParentTemplateId ?? template.Id;
        var earlier = await TemplateVersionsCollection!.Find(v => v.TemplateId == templateId).ToListAsync();
        return earlier.Any(v =>
            string.Equals(v.Template.Version.Trim(), template.Version.Trim(), StringComparison.OrdinalIgnoreCase)
            && !v.HasContentOf(template));
    }

    /// <summary>
    /// The template that this VM was deployed from, as it was then. VMs from before versions were
    /// kept, and those from an author's draft, have only the template as it is now.
    /// </summary>
    public async Task<VmTemplate?> GetTemplateOfVmAsync(VirtualMachine vm)
    {
        if (string.IsNullOrEmpty(vm.TemplateId)) return null;
        if (vm.TemplateVersionNumber == 0 || !_useMongoDB) return await GetTemplateByIdAsync(vm.TemplateId);

        return (await GetTemplateVersionAsync(vm.TemplateId, vm.TemplateVersionNumber))?.Template;
    }

    /// <summary>Copies of what was published before versions were kept.</summary>
    public async Task KeepPublishedTemplatesAsync()
    {
        foreach (var template in await GetTemplatesByStatusAsync(TemplateStatus.Published))
            await KeepVersionAsync(template);
    }

    /// <summary>Only the rating: saving a whole template here could undo a version published meanwhile.</summary>
    public async Task SetTemplateRatingAsync(string templateId, double average, int total, int[] distribution)
    {
        if (!_useMongoDB) return;
        await TemplatesCollection!.UpdateOneAsync(t => t.Id == templateId, Builders<VmTemplate>.Update
            .Set(t => t.AverageRating, average)
            .Set(t => t.TotalReviews, total)
            .Set(t => t.RatingDistribution, distribution));
    }

    public async Task<bool> IncrementTemplateDeploymentCountAsync(string templateId)
    {
        if (!_useMongoDB) return false;

        try
        {
            var update = Builders<VmTemplate>.Update
                .Inc(t => t.DeploymentCount, 1)
                .Set(t => t.LastDeployedAt, DateTime.UtcNow)
                .Set(t => t.UpdatedAt, DateTime.UtcNow);

            var result = await TemplatesCollection!.UpdateOneAsync(
                t => t.Id == templateId,
                update);

            return result.ModifiedCount > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to increment deployment count for template: {TemplateId}",
                templateId);
            return false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // Template Category Operations
    // ════════════════════════════════════════════════════════════════════════

    public async Task<List<TemplateCategory>> GetCategoriesAsync()
    {
        if (!_useMongoDB) return new List<TemplateCategory>();

        try
        {
            return await CategoriesCollection!
                .Find(_ => true)
                .SortBy(c => c.DisplayOrder)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get categories");
            return new List<TemplateCategory>();
        }
    }

    public async Task<TemplateCategory> SaveCategoryAsync(TemplateCategory category)
    {
        if (!_useMongoDB)
        {
            _logger.LogWarning("Cannot save category - MongoDB not configured");
            return category;
        }

        try
        {
            category.UpdatedAt = DateTime.UtcNow;

            await CategoriesCollection!.ReplaceOneAsync(
                c => c.Id == category.Id,
                category,
                new ReplaceOptions { IsUpsert = true });

            _logger.LogInformation("Saved category: {CategoryName} ({CategoryId})",
                category.Name, category.Id);

            return category;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save category: {CategoryName}", category.Name);
            throw;
        }
    }

    public async Task UpdateCategoryCountsAsync()
    {
        if (!_useMongoDB) return;

        try
        {
            var categories = await GetCategoriesAsync();

            foreach (var category in categories)
            {
                var count = await TemplatesCollection!
                    .CountDocumentsAsync(t =>
                        t.Category == category.Slug &&
                        t.Status == TemplateStatus.Published &&
                        t.Visibility == TemplateVisibility.Public);

                category.TemplateCount = (int)count;
                category.UpdatedAt = DateTime.UtcNow;

                await CategoriesCollection!.ReplaceOneAsync(
                    c => c.Id == category.Id,
                    category);
            }

            _logger.LogInformation("Updated template counts for {Count} categories",
                categories.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update category counts");
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // Template Author Queries
    // ════════════════════════════════════════════════════════════════════════

    public async Task<List<VmTemplate>> GetTemplatesByAuthorAsync(string authorId)
    {
        if (!_useMongoDB) return new List<VmTemplate>();

        try
        {
            return await TemplatesCollection!
                .Find(t => t.AuthorId == authorId)
                .SortByDescending(t => t.UpdatedAt)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get templates for author: {AuthorId}", authorId);
            return new List<VmTemplate>();
        }
    }

    /// <summary>
    /// Author's templates for the My Templates LIST view. Same query as
    /// GetTemplatesByAuthorAsync but with the heavy fields projected OUT
    /// server-side — inlined Artifacts (tens of kB on seeded platform templates),
    /// CloudInitTemplate, LongDescription, AiAssessment — so a list that only
    /// renders name/status/counts doesn't drag ~1 MB across the wire. Returns
    /// PARTIAL VmTemplate objects (those fields empty); display only — never
    /// re-save one of these, or the projected-out fields would be wiped. Full
    /// documents come from GetTemplatesByAuthorAsync.
    /// </summary>
    public async Task<List<VmTemplate>> GetAuthorTemplateListAsync(string authorId)
    {
        if (!_useMongoDB) return new List<VmTemplate>();

        try
        {
            var lean = Builders<VmTemplate>.Projection
                .Exclude(t => t.Artifacts)
                .Exclude(t => t.CloudInitTemplate)
                .Exclude(t => t.RoleCloudInit)
                .Exclude(t => t.LongDescription)
                .Exclude(t => t.AiAssessment);

            return await TemplatesCollection!
                .Find(t => t.AuthorId == authorId)
                .SortByDescending(t => t.UpdatedAt)
                .Project<VmTemplate>(lean)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list templates for author: {AuthorId}", authorId);
            return new List<VmTemplate>();
        }
    }

    /// <summary>
    /// Per-template earnings for the given author revenue wallets, summed from the
    /// settlement ledger (usageRecords, Kind = TemplateFee).
    /// Attribution is VmId → VirtualMachine.TemplateId; VMs are retained after
    /// deletion (soft-delete), so historical fees resolve too. Returns net
    /// (NodeShare) and gross (TotalCost) keyed by template id.
    /// </summary>
    public async Task<Dictionary<string, TemplateEarnings>> GetTemplateFeeEarningsAsync(HashSet<string> revenueWallets)
    {
        var result = new Dictionary<string, TemplateEarnings>();
        if (!_useMongoDB || revenueWallets.Count == 0) return result;

        try
        {
            // Ignore case: the same address may be spelled with or without checksum capitals.
            var fees = await UsageRecordsCollection!
                .Find(r => r.Kind == UsageKind.TemplateFee && revenueWallets.Contains(r.PayeeWallet!),
                    new FindOptions { Collation = new Collation("en", strength: CollationStrength.Secondary) })
                .ToListAsync();
            if (fees.Count == 0) return result;

            var vmIds = fees.Select(f => f.VmId).Distinct().ToList();
            var vms = await VmsCollection!
                .Find(v => vmIds.Contains(v.Id))
                .ToListAsync();

            var vmToTemplate = new Dictionary<string, string>();
            foreach (var v in vms)
                if (!string.IsNullOrEmpty(v.TemplateId)) vmToTemplate[v.Id] = v.TemplateId!;

            foreach (var f in fees)
            {
                if (!vmToTemplate.TryGetValue(f.VmId, out var templateId)) continue;
                if (!result.TryGetValue(templateId, out var e))
                {
                    e = new TemplateEarnings();
                    result[templateId] = e;
                }
                e.Net += f.NodeShare;
                e.Gross += f.TotalCost;
                e.Deploys++;
            }
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to compute template fee earnings");
            return result;
        }
    }

    public async Task<bool> DeleteTemplateAsync(string templateId)
    {
        if (!_useMongoDB) return false;

        try
        {
            var result = await TemplatesCollection!.DeleteOneAsync(t => t.Id == templateId);
            return result.DeletedCount > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete template: {TemplateId}", templateId);
            return false;
        }
    }

    // ════════════════════════════════════════════════════════════════════════
    // Marketplace Review Operations
    // ════════════════════════════════════════════════════════════════════════

    public async Task<MarketplaceReview> SaveReviewAsync(MarketplaceReview review)
    {
        if (!_useMongoDB)
        {
            _logger.LogWarning("Cannot save review - MongoDB not configured");
            return review;
        }

        try
        {
            review.UpdatedAt = DateTime.UtcNow;

            await ReviewsCollection!.ReplaceOneAsync(
                r => r.Id == review.Id,
                review,
                new ReplaceOptions { IsUpsert = true });

            _logger.LogInformation("Saved review {ReviewId} for {ResourceType}/{ResourceId}",
                review.Id, review.ResourceType, review.ResourceId);

            return review;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to save review: {ReviewId}", review.Id);
            throw;
        }
    }

    public async Task<List<MarketplaceReview>> GetReviewsAsync(
        string resourceType,
        string resourceId,
        int limit = 50,
        int skip = 0)
    {
        if (!_useMongoDB) return new List<MarketplaceReview>();

        try
        {
            return await ReviewsCollection!
                .Find(r => r.ResourceType == resourceType
                        && r.ResourceId == resourceId
                        && r.Status == ReviewStatus.Active)
                .SortByDescending(r => r.CreatedAt)
                .Skip(skip)
                .Limit(limit)
                .ToListAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get reviews for {ResourceType}/{ResourceId}",
                resourceType, resourceId);
            return new List<MarketplaceReview>();
        }
    }

    public async Task<MarketplaceReview?> GetReviewByReviewerAsync(
        string resourceType,
        string resourceId,
        string reviewerId)
    {
        if (!_useMongoDB) return null;

        try
        {
            return await ReviewsCollection!
                .Find(r => r.ResourceType == resourceType
                        && r.ResourceId == resourceId
                        && r.ReviewerId == reviewerId
                        && r.Status == ReviewStatus.Active)
                .FirstOrDefaultAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get review by reviewer {ReviewerId} for {ResourceType}/{ResourceId}",
                reviewerId, resourceType, resourceId);
            return null;
        }
    }

    public async Task<(double averageRating, int totalReviews, int[] distribution)> GetRatingAggregateAsync(
        string resourceType,
        string resourceId)
    {
        if (!_useMongoDB) return (0, 0, new int[5]);

        try
        {
            var reviews = await ReviewsCollection!
                .Find(r => r.ResourceType == resourceType
                        && r.ResourceId == resourceId
                        && r.Status == ReviewStatus.Active)
                .ToListAsync();

            if (reviews.Count == 0)
                return (0, 0, new int[5]);

            var distribution = new int[5];
            foreach (var review in reviews)
            {
                if (review.Rating >= 1 && review.Rating <= 5)
                    distribution[review.Rating - 1]++;
            }

            var average = reviews.Average(r => r.Rating);
            return (Math.Round(average, 2), reviews.Count, distribution);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get rating aggregate for {ResourceType}/{ResourceId}",
                resourceType, resourceId);
            return (0, 0, new int[5]);
        }
    }
}
