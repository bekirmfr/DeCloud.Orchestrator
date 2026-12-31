using DeCloud.Orchestrator.Services;
using DeCloud.Orchestrator.Services.CloudInit;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Models;
using Orchestrator.Interfaces;
using Orchestrator.Interfaces.VmScheduling;
using Orchestrator.Models;
using Orchestrator.Persistence;
using System.Text.RegularExpressions;

namespace Orchestrator.Services;

/// <summary>
/// Service for managing VM templates in the marketplace.
/// Supports platform-curated and user-created (community) templates.
/// </summary>
public class TemplateService : ITemplateService
{
    private readonly DataStore _dataStore;
    private readonly ICentralIngressService _ingressService;
    private readonly IWalletBlocklistService _blocklist;
    private readonly ITosService _tos;
    private readonly IBaseTenantSource _baseTenantSource;
    private readonly IConstraintEvaluator _constraints;
    private readonly NoticeService _notices;
    private readonly ILogger<TemplateService> _logger;

    // Cloud-init variable pattern: ${VARIABLE_NAME}
    private static readonly Regex VariablePattern = new(@"\$\{([A-Z_]+)\}", RegexOptions.Compiled);

    // Reserved author names that community users cannot claim
    private static readonly HashSet<string> ReservedAuthorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DeCloud", "DeCloud Official", "Platform", "Admin", "System"
    };

    public TemplateService(
        DataStore dataStore,
        ICentralIngressService ingressService,
        IWalletBlocklistService blocklist,
        ITosService tos,
        IBaseTenantSource baseTenantSource,
        IConstraintEvaluator constraints,
        NoticeService notices,
        ILogger<TemplateService> logger)
    {
        _dataStore = dataStore;
        _ingressService = ingressService;
        _blocklist = blocklist;
        _tos = tos;
        _baseTenantSource = baseTenantSource;
        _constraints = constraints;
        _notices = notices;
        _logger = logger;
    }

    /// <summary>
    /// Authored templates only: compose the raw role layer
    /// (<see cref="VmTemplate.RoleCloudInit"/>) over base-tenant into
    /// <see cref="VmTemplate.CloudInitTemplate"/>, and attach the base-tenant variable
    /// declarations so the base placeholders resolve at render. No-op when RoleCloudInit
    /// is empty — platform/seeded templates set CloudInitTemplate directly and are not
    /// composed here.
    ///
    /// <para>
    /// Must run BEFORE validation: validation requires a non-empty, deploy-ready
    /// CloudInitTemplate, which this produces. <see cref="TemplateComposer.Compose"/>
    /// throws <see cref="InvalidOperationException"/> if the role declares a base-owned
    /// scalar (ssh_pwauth, hostname, disable_root, ...); the caller surfaces that as a
    /// 400 naming the offending scalar.
    /// </para>
    /// </summary>
    public async Task ComposeAuthoredCloudInitAsync(VmTemplate template, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(template.RoleCloudInit))
            return;

        var baseLayer = await _baseTenantSource.GetAsync(ct);

        template.CloudInitTemplate = TemplateComposer.Compose(
            baseLayer,
            template.RoleCloudInit,
            baseName: "base-tenant.yaml",
            roleName: $"authored/{(string.IsNullOrEmpty(template.Slug) ? "role" : template.Slug)}");

        // Attach base-tenant variable declarations (VM_ID, CA_PUBLIC_KEY, ...) so their
        // __PLACEHOLDERS__ resolve at render. Author-declared names win over base.
        var declared = new HashSet<string>(
            template.Variables.Select(v => v.Name), StringComparer.Ordinal);
        foreach (var v in BaseTenantVariables.Build())
        {
            if (declared.Add(v.Name))
                template.Variables.Add(v);
        }
    }


    // ════════════════════════════════════════════════════════════════════════
    // Template Queries
    // ════════════════════════════════════════════════════════════════════════

    public async Task<VmTemplate?> GetTemplateByIdAsync(string templateId)
    {
        try
        {
            return await _dataStore.GetTemplateByIdAsync(templateId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get template by ID: {TemplateId}", templateId);
            return null;
        }
    }

    public Task<List<TemplateVersionSummary>> GetTemplateVersionsAsync(string templateId) =>
        _dataStore.GetTemplateVersionsAsync(templateId);

    public async Task<VmTemplate?> GetTemplateBySlugAsync(string slug)
    {
        try
        {
            return await _dataStore.GetTemplateBySlugAsync(slug);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get template by slug: {Slug}", slug);
            return null;
        }
    }

    public async Task<List<VmTemplateSummary>> GetTemplatesAsync(TemplateQuery query)
    {
        try
        {
            var templates = await _dataStore.GetTemplatesAsync(
                category: query.Category,
                requiresGpu: query.RequiresGpu,
                tags: query.Tags,
                featuredOnly: query.FeaturedOnly,
                sortBy: query.SortBy,
                // Search and limit are applied BY THE DATABASE. They used to run
                // here, in memory, after every published template had already been
                // fetched — so ?limit=10 still transferred the whole collection.
                searchTerm: query.SearchTerm,
                limit: query.Limit);

            return templates;
        }
        catch (Exception ex)
        {
            // Deliberately NOT swallowed. Returning [] here made a Mongo driver
            // timeout indistinguishable from an empty marketplace — the endpoint
            // answered 200 {"success":true,"data":[]} and every client rendered
            // "no templates" for a server fault. This was the SECOND swallow on
            // this path (DataStore had one too), so fixing only the lower one
            // would have changed nothing. MarketplaceController already turns a
            // throw into 500 INTERNAL_ERROR.
            _logger.LogError(ex, "Failed to get templates with query");
            throw;
        }
    }

    public async Task<List<VmTemplateSummary>> GetFeaturedTemplatesAsync(int limit = 10)
    {
        try
        {
            return await GetTemplatesAsync(new TemplateQuery
            {
                FeaturedOnly = true,
                SortBy = "popular",
                Limit = limit
            });
        }
        catch (Exception ex)
        {
            // Same reasoning as GetTemplatesAsync — surface the fault.
            _logger.LogError(ex, "Failed to get featured templates");
            throw;
        }
    }

    public async Task<List<TemplateCategory>> GetCategoriesAsync()
    {
        try
        {
            return await _dataStore.GetCategoriesAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get categories");
            return new List<TemplateCategory>();
        }
    }

    public async Task<List<VmTemplate>> GetAuthorTemplateListAsync(string authorId)
    {
        try
        {
            return await _dataStore.GetAuthorTemplateListAsync(authorId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list templates for author: {AuthorId}", authorId);
            return new List<VmTemplate>();
        }
    }

    public async Task<List<VmTemplate>> GetTemplatesByAuthorAsync(string authorId)
    {
        try
        {
            return await _dataStore.GetTemplatesByAuthorAsync(authorId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get templates for author: {AuthorId}", authorId);
            return new List<VmTemplate>();
        }
    }

    public async Task<Dictionary<string, TemplateEarnings>> GetTemplateEarningsAsync(string authorId)
    {
        var templates = await GetTemplatesByAuthorAsync(authorId);
        if (templates.Count == 0) return new Dictionary<string, TemplateEarnings>();

        // Wallets that receive this author's template fees (defaults to the author id).
        var wallets = templates
            .Select(t => string.IsNullOrEmpty(t.AuthorRevenueWallet) ? authorId : t.AuthorRevenueWallet!)
            .Where(w => !string.IsNullOrEmpty(w))
            .ToHashSet();

        var earnings = await _dataStore.GetTemplateFeeEarningsAsync(wallets);

        // Keep only this author's own templates (guards against a shared revenue wallet).
        var mine = templates.Select(t => t.Id).ToHashSet();
        return earnings
            .Where(kv => mine.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);
    }


    // ════════════════════════════════════════════════════════════════════════
    // Template Management
    // ════════════════════════════════════════════════════════════════════════

    public async Task<VmTemplate> CreateTemplateAsync(VmTemplate template)
    {
        // ── Compliance: Terms of Service gate (community templates only) ─────────
        // Publication is the surface that matters, and it is gated separately — but
        // a draft is still content stored on the platform for a wallet, and failing
        // here rather than at publish is both honest and kinder: nobody should
        // compose an entire template only to be told at the last step that they
        // never agreed to the terms. Platform-curated templates are exempt (see the
        // publish gate). Author identity comes from the caller-set AuthorId, which
        // MarketplaceController takes from the authenticated principal.
        if (template.IsCommunity && !await _tos.HasAcceptedCurrentAsync(template.AuthorId))
            throw new UnauthorizedAccessException(
                "You must accept the current Terms of Service before creating a template.");
        try
        {
            // Validate before creating
            var validation = await ValidateTemplateAsync(template);
            if (!validation.IsValid)
            {
                throw new ArgumentException($"Template validation failed: {string.Join(", ", validation.Errors)}");
            }

            // Ensure timestamps
            template.CreatedAt = DateTime.UtcNow;
            template.UpdatedAt = DateTime.UtcNow;

            // Community templates start unverified and unfeatured, and can never be
            // created directly in Published — the only path to Published is
            // publish → review → approve.
            if (template.IsCommunity)
            {
                template.IsVerified = false;
                template.IsFeatured = false;
                if (template.Status == TemplateStatus.Published)
                    template.Status = TemplateStatus.Draft;
            }

            // Initialize rating fields
            template.AverageRating = 0;
            template.TotalReviews = 0;
            template.RatingDistribution = new int[5];

            // Save to database
            var saved = await _dataStore.SaveTemplateAsync(template);

            _logger.LogInformation(
                "Created template: {TemplateName} ({TemplateId}) by {AuthorId} in category {Category}",
                saved.Name, saved.Id, saved.AuthorId, saved.Category);

            // Update category counts if published + public
            if (saved.Status == TemplateStatus.Published && saved.Visibility == TemplateVisibility.Public)
            {
                await UpdateCategoryCountsAsync();
            }

            return saved;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create template: {TemplateName}", template.Name);
            throw;
        }
    }

    public async Task<VmTemplate> UpdateTemplateAsync(VmTemplate template, bool isAdmin = false)
    {
        try
        {
            // Restore server-owned fields from the stored record before validating, so
            // validation sees the real values rather than the edit form's omitted defaults
            // (e.g. a revision's ParentTemplateId for the slug carve-out, AuthorName for the
            // reserved-name check). RestoreServerOwnedFields is the single source of truth.
            var existing = await GetTemplateByIdAsync(template.Id);
            if (existing != null)
                RestoreServerOwnedFields(template, existing);

            // Content that changes in place is a new version, and the script led to the one before.
            if (existing is { Status: TemplateStatus.Published } && !string.IsNullOrEmpty(template.UpgradeScript) &&
                template.UpgradeScript == existing.UpgradeScript && !TemplateVersion.Of(existing, 0).HasContentOf(template))
                (template.UpgradeScript, template.UpgradesFromAnyVersion) = (null, false);

            // Validate before updating
            var validation = await ValidateTemplateAsync(template);
            if (!validation.IsValid)
            {
                throw new ArgumentException($"Template validation failed: {string.Join(", ", validation.Errors)}");
            }

            // Enforce review-pipeline transitions (field restore already ran above)
            if (existing != null)
            {
                // A template under review is locked: a non-admin cannot change its content
                // until they cancel the review (→ Draft). Admins (the reviewer) are exempt.
                if (!isAdmin && existing.Status == TemplateStatus.PendingReview)
                    throw new InvalidOperationException(
                        "Template is under review and cannot be edited. Cancel the review first.");

                // Admin can change classification flags; regular users cannot
                if (!isAdmin)
                {
                    template.IsCommunity = existing.IsCommunity;
                    template.IsVerified = existing.IsVerified;
                    template.IsFeatured = existing.IsFeatured;

                    // Status transitions to Published / PendingReview are owned by the
                    // review pipeline (publish → review → approve), never by an
                    // arbitrary update. Clamp any such attempt to the existing status.
                    if (template.Status is TemplateStatus.Published or TemplateStatus.PendingReview
                        && template.Status != existing.Status)
                    {
                        template.Status = existing.Status;
                    }

                    // A published community template is immutable in place — every change
                    // (payload, cosmetic, or artifacts) goes through a reviewed revision so
                    // the live version is never altered without review. The author edits the
                    // revision (POST {id}/revise), not the live template.
                    if (existing.IsCommunity && existing.Status == TemplateStatus.Published)
                    {
                        throw new InvalidOperationException(
                            "A published template can't be edited directly. Use \"New version\" to make changes for review.");
                    }
                }
            }

            template.UpdatedAt = DateTime.UtcNow;

            var updated = await _dataStore.SaveTemplateAsync(template);

            _logger.LogInformation(
                "Updated template: {TemplateName} ({TemplateId})",
                updated.Name, updated.Id);

            return updated;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update template: {TemplateId}", template.Id);
            throw;
        }
    }

    /// <summary>
    /// Restore the fields the edit form never sends and a caller must not change: author
    /// identity, the revision link, accrued history (ratings, deploy counts), the internal
    /// revision counter, and artifacts (managed through their own endpoints, so an edit
    /// payload's empty list must not wipe them). Single source of truth for "server-owned on
    /// update" — call on an incoming edit before validating, so validation sees the stored
    /// values rather than the PUT body's model defaults. User-editable fields (name,
    /// description, tags, specs, pricing, visibility, revenue wallet) and review/classification
    /// transitions are intentionally left untouched.
    /// </summary>
    public void RestoreServerOwnedFields(VmTemplate incoming, VmTemplate existing)
    {
        incoming.AuthorId = existing.AuthorId;
        incoming.AuthorName = existing.AuthorName;
        incoming.ParentTemplateId = existing.ParentTemplateId;
        incoming.KeepHistoryOf(existing);
        incoming.Revision = existing.Revision;
        incoming.Artifacts = existing.Artifacts;
    }

    public async Task SaveTemplateDirectAsync(VmTemplate template)
    {
        template.UpdatedAt = DateTime.UtcNow;
        await _dataStore.SaveTemplateAsync(template);
        _logger.LogInformation("Saved template: {Name} ({Id})", template.Name, template.Id);
    }

    public async Task<bool> DeleteTemplateAsync(string templateId, string requesterId)
    {
        try
        {
            var template = await GetTemplateByIdAsync(templateId);
            if (template == null)
            {
                _logger.LogWarning("Template not found for deletion: {TemplateId}", templateId);
                return false;
            }

            // Only the author can delete their template
            if (template.AuthorId != requesterId)
            {
                _logger.LogWarning(
                    "Unauthorized deletion attempt on template {TemplateId} by {RequesterId} (owner: {AuthorId})",
                    templateId, requesterId, template.AuthorId);
                throw new UnauthorizedAccessException("Only the template author can delete this template");
            }

            var deleted = await _dataStore.DeleteTemplateAsync(templateId);

            if (deleted)
            {
                // A revision is meaningless without its parent — cascade-delete any open
                // revision pointing at this template (author-scoped; a revision shares the
                // parent's author).
                var revisions = (await GetTemplatesByAuthorAsync(requesterId))
                    .Where(t => t.ParentTemplateId == templateId)
                    .ToList();
                foreach (var rev in revisions)
                    await _dataStore.DeleteTemplateAsync(rev.Id);

                _logger.LogInformation("Deleted template: {TemplateName} ({TemplateId}) by {AuthorId}",
                    template.Name, templateId, requesterId);
                await UpdateCategoryCountsAsync();
            }

            return deleted;
        }
        catch (UnauthorizedAccessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete template: {TemplateId}", templateId);
            return false;
        }
    }

    public async Task<VmTemplate> PublishTemplateAsync(string templateId, string requesterId)
    {
        var template = await GetTemplateByIdAsync(templateId);
        if (template == null)
            throw new ArgumentException($"Template not found: {templateId}");

        if (template.AuthorId != requesterId)
            throw new UnauthorizedAccessException("Only the template author can publish this template");

        // ── Compliance: enforcement gate ─────────────────────────────────────────
        // A suspended or denylisted author cannot publish. Templates are the highest-
        // leverage amplification surface (one public template deploys many times), so
        // the same predicate that guards VM creation guards publication. Checked at
        // action time, server-side; the reason is deliberately not surfaced.
        if (await _blocklist.IsWalletBlockedAsync(template.AuthorId))
            throw new UnauthorizedAccessException("This account is not permitted to publish templates.");

        // ── Compliance: Terms of Service gate (community templates only) ─────────
        // Publishing puts content in front of every user of the platform, so the
        // author must be bound by the terms that make it actionable — the same
        // reason the VM-create gate exists. Checked server-side at action time,
        // never via a JWT claim, so a version bump bites immediately (Decision 16).
        // Platform-curated templates are admin-authored — the platform's own
        // content, not a user's — and are exempt, exactly as system VMs are exempt
        // from the VM-create gate.
        if (template.IsCommunity && !await _tos.HasAcceptedCurrentAsync(template.AuthorId))
            throw new UnauthorizedAccessException(
                "You must accept the current Terms of Service before publishing a template.");

        if (template.Status == TemplateStatus.Published)
            throw new InvalidOperationException("Template is already published");

        if (template.Status == TemplateStatus.PendingReview)
            throw new InvalidOperationException("Template is already submitted for review");

        // Verify each artifact's SHA256 by fetching the source URL.
        // This is done once at publish time; subsequent downloads by node agents
        // trust the stored hash. Rejects the publish if any artifact's bytes
        // do not match the declared hash.
        if (template.Artifacts.Count > 0)
        {
            await VerifyArtifactsAsync(template, ct: CancellationToken.None);
        }

        // Full validation before publishing
        var validation = await ValidateTemplateAsync(template);
        if (!validation.IsValid)
            throw new ArgumentException($"Template validation failed: {string.Join(", ", validation.Errors)}");

        // Paid templates must have a revenue wallet
        if (template.PricingModel == TemplatePricingModel.PerDeploy && string.IsNullOrEmpty(template.AuthorRevenueWallet))
            throw new ArgumentException("Paid templates require an author revenue wallet address");

        // One name, one content: users tell versions apart by it.
        if (await _dataStore.IsVersionNameTakenAsync(template))
            throw new ArgumentException(
                $"This template already has a version {template.Version}. Edit it and give the new version another name.");

        // Community templates go to admin review, not live. Platform templates
        // (admin-authored, IsCommunity == false) publish directly. The only path a
        // community template reaches Published is via admin approval (slice 2).
        template.Status = template.IsCommunity
            ? TemplateStatus.PendingReview
            : TemplateStatus.Published;
        template.UpdatedAt = DateTime.UtcNow;

        var published = await _dataStore.SaveTemplateAsync(template);

        if (published.Status == TemplateStatus.PendingReview)
        {
            _logger.LogInformation(
                "Template {TemplateName} ({TemplateId}) by {AuthorId} submitted for review",
                published.Name, published.Id, published.AuthorId);
            // One a day for each author, however many they submit.
            await _notices.AddForAdminsAsync($"template-review:{published.UpdatedAt:yyyy-MM-dd}:{published.AuthorId}",
                VmMessageLevel.Info, $"The template {published.Name} waits for your review.", "/admin/templates");
        }
        else
            _logger.LogInformation(
                "Published template: {TemplateName} ({TemplateId}) by {AuthorId}",
                published.Name, published.Id, published.AuthorId);

        // Category counts reflect only Published + Public templates, so a PendingReview
        // template isn't counted — this is a no-op for it, but harmless.
        await UpdateCategoryCountsAsync();

        return published;
    }

    public async Task<VmTemplate> ReviseTemplateAsync(string templateId, string requesterId)
    {
        var parent = await GetTemplateByIdAsync(templateId)
            ?? throw new KeyNotFoundException($"Template '{templateId}' not found");

        if (!string.Equals(parent.AuthorId, requesterId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only the author can revise this template.");

        // Versioning is a community-template concern; platform templates are admin-edited in place.
        if (!parent.IsCommunity)
            throw new InvalidOperationException("Only community templates use versioned revisions.");

        if (parent.Status != TemplateStatus.Published)
            throw new InvalidOperationException(
                "Only a published template is revised. Edit a draft or rejected template directly.");

        // At most one open revision per parent — idempotent: return the existing one so a
        // second "New version" reopens it rather than forking the review queue.
        var mine = await GetTemplatesByAuthorAsync(requesterId);
        var existing = mine.FirstOrDefault(t => t.ParentTemplateId == parent.Id);
        if (existing != null) return existing;

        // Deep clone via JSON round-trip so nested lists/specs are copied, not shared.
        var json = System.Text.Json.JsonSerializer.Serialize(parent);
        var revision = System.Text.Json.JsonSerializer.Deserialize<VmTemplate>(json)!;

        revision.Id = Guid.NewGuid().ToString();
        revision.ParentTemplateId = parent.Id;
        revision.Status = TemplateStatus.Draft;
        revision.IsVerified = false;
        revision.IsFeatured = false;
        revision.ReviewedBy = null;
        revision.ReviewedAt = null;
        revision.RejectionReason = null;
        revision.CreatedAt = DateTime.UtcNow;
        revision.UpdatedAt = DateTime.UtcNow;
        (revision.UpgradeScript, revision.UpgradesFromAnyVersion) = (null, false); // that one led to the parent
        // Accrued history belongs to the live parent, not the revision.
        revision.AverageRating = 0;
        revision.TotalReviews = 0;
        revision.RatingDistribution = new int[5];
        revision.DeploymentCount = 0;
        revision.LastDeployedAt = null;

        // Heal a legacy/reserved author name (e.g. a community template that picked up the
        // platform default "DeCloud" through an edit made before AuthorName was preserved),
        // so the new version passes the reserved-name check on publish and the corrected
        // name is carried onto the parent when the revision is promoted.
        if (!string.IsNullOrWhiteSpace(revision.AuthorName) && ReservedAuthorNames.Contains(revision.AuthorName))
            revision.AuthorName = revision.AuthorId.Length > 10
                ? $"{revision.AuthorId[..6]}...{revision.AuthorId[^4..]}"
                : revision.AuthorId;

        var saved = await _dataStore.SaveTemplateAsync(revision);
        _logger.LogInformation(
            "Author {Author} opened revision {RevisionId} of template {ParentId} ({Name})",
            requesterId, saved.Id, parent.Id, parent.Name);
        return saved;
    }

    public async Task<VmTemplate> ApproveTemplateAsync(string templateId, string reviewerId, DateTime seen)
    {
        var template = await GetTemplateByIdAsync(templateId)
            ?? throw new KeyNotFoundException($"Template '{templateId}' not found");

        if (template.Status != TemplateStatus.PendingReview)
            throw new InvalidOperationException(
                $"Template is not pending review (status: {template.Status}).");

        // The author can withdraw, edit and submit again while an admin is reading.
        if (template.UpdatedAt != seen.ToUniversalTime())
            throw new InvalidOperationException(
                "This template changed after you opened it. Please check it again before you approve it.");

        // ── Compliance: enforcement gate ─────────────────────────────────────────
        // The publish gate ran when the author submitted; a wallet can be suspended or
        // denylisted while its submission waits in the queue. Approving then would push
        // a taken-down author's template live — the exact amplification a takedown
        // exists to stop. Same predicate as publish, checked at action time.
        if (await _blocklist.IsWalletBlockedAsync(template.AuthorId))
            throw new InvalidOperationException(
                "The author of this template is suspended or blocked; it cannot be approved. " +
                "Lift the enforcement action first if that is intended.");

        // A revision promotes onto its live parent in place instead of self-publishing, so
        // the parent keeps its id, slug, reviews, and deploy history — and the live version
        // is never pulled from the marketplace during review.
        if (template.ParentTemplateId != null)
        {
            var parent = await GetTemplateByIdAsync(template.ParentTemplateId);
            if (parent != null)
            {
                var revisionId = template.Id;

                // Carry the parent's identity, accrued history, and admin curation onto the
                // revision, then save it over the parent document. Copying identity forward
                // (not payload backward) can't miss an author-edited field. Artifacts ride
                // with the revision — a new version may legitimately change them.
                template.Id = parent.Id;
                template.AuthorId = parent.AuthorId;
                template.KeepHistoryOf(parent);
                template.IsFeatured = parent.IsFeatured;
                template.IsCommunity = parent.IsCommunity;
                template.ParentTemplateId = null;
                template.Status = TemplateStatus.Published;
                template.IsVerified = true;
                template.ReviewedBy = reviewerId;
                template.ReviewedAt = DateTime.UtcNow;
                template.RejectionReason = null;
                template.UpdatedAt = DateTime.UtcNow;

                var promoted = await _dataStore.SaveTemplateAsync(template);
                await _dataStore.DeleteTemplateAsync(revisionId);
                await UpdateCategoryCountsAsync();

                _logger.LogInformation(
                    "Promoted revision {RevisionId} onto template {TemplateId} ({Name}) by {Reviewer}",
                    revisionId, promoted.Id, promoted.Name, reviewerId);
                await TellApprovedAsync(promoted, "The new version of your");
                return promoted;
            }

            // Parent deleted mid-review → publish the revision standalone.
            template.ParentTemplateId = null;
        }

        template.Status = TemplateStatus.Published;
        template.IsVerified = true;          // marketplace "reviewed" badge
        template.ReviewedBy = reviewerId;
        template.ReviewedAt = DateTime.UtcNow;
        template.RejectionReason = null;
        template.UpdatedAt = DateTime.UtcNow;

        var saved = await _dataStore.SaveTemplateAsync(template);
        await UpdateCategoryCountsAsync();

        _logger.LogInformation("Approved template {TemplateId} ({Name}) by {Reviewer}",
            saved.Id, saved.Name, reviewerId);
        await TellApprovedAsync(saved, "Your");
        return saved;
    }

    private Task<bool> TellApprovedAsync(VmTemplate template, string whose) =>
        _notices.AddAsync(template.AuthorId, $"template-approved:{template.Id}:{template.ReviewedAt!.Value.Ticks}", VmMessageLevel.Info,
            $"{whose} template {template.Name} was approved and is in the marketplace.", $"/my-templates/{template.Id}");

    public async Task<VmTemplate> RejectTemplateAsync(string templateId, string reviewerId, string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("A rejection reason is required.");

        var template = await GetTemplateByIdAsync(templateId)
            ?? throw new KeyNotFoundException($"Template '{templateId}' not found");

        if (template.Status != TemplateStatus.PendingReview)
            throw new InvalidOperationException(
                $"Template is not pending review (status: {template.Status}).");

        template.Status = TemplateStatus.Rejected;
        template.IsVerified = false;
        template.ReviewedBy = reviewerId;
        template.ReviewedAt = DateTime.UtcNow;
        template.RejectionReason = reason;
        template.UpdatedAt = DateTime.UtcNow;

        var saved = await _dataStore.SaveTemplateAsync(template);

        _logger.LogInformation("Rejected template {TemplateId} ({Name}) by {Reviewer}: {Reason}",
            saved.Id, saved.Name, reviewerId, reason);
        await _notices.AddAsync(saved.AuthorId, $"template-rejected:{saved.Id}:{saved.ReviewedAt!.Value.Ticks}", VmMessageLevel.Warning,
            $"Your template {saved.Name} was not approved: {reason}", $"/my-templates/{saved.Id}");
        return saved;
    }

    public async Task<List<VmTemplate>> GetPendingReviewTemplatesAsync()
        => await _dataStore.GetTemplatesByStatusAsync(TemplateStatus.PendingReview);

    public async Task<int> ArchiveAuthorTemplatesAsync(string authorId, CancellationToken ct = default)
    {
        // All statuses come back; we act only on live community listings.
        var mine = await GetTemplatesByAuthorAsync(authorId);
        var live = mine.Where(t => t.IsCommunity && t.Status == TemplateStatus.Published).ToList();
        if (live.Count == 0) return 0;

        var archived = 0;
        foreach (var t in live)
        {
            try
            {
                t.Status = TemplateStatus.Archived;
                t.UpdatedAt = DateTime.UtcNow;
                await _dataStore.SaveTemplateAsync(t);
                archived++;
                _logger.LogWarning(
                    "Compliance: archived template {TemplateId} ({Name}) authored by {AuthorId}",
                    t.Id, t.Name, authorId);
            }
            catch (Exception ex)
            {
                // Keep going: one failed write must not leave the rest of an author's
                // listings live. The count returned is what actually landed, and it is
                // recorded on the enforcement action.
                _logger.LogError(ex, "Compliance: failed to archive template {TemplateId}", t.Id);
            }
        }

        // Category counts tally Published + Public only, so they are now stale.
        if (archived > 0) await UpdateCategoryCountsAsync();   // [VERIFY-A]
        return archived;
    }

    public async Task<VmTemplate> CancelReviewAsync(string templateId, string requesterId)
    {
        var template = await GetTemplateByIdAsync(templateId)
            ?? throw new KeyNotFoundException($"Template '{templateId}' not found");

        // Author-only. Withdrawing is the mirror of submitting, so it stays with the owner.
        if (!string.Equals(template.AuthorId, requesterId, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Only the author can cancel a review.");

        if (template.Status != TemplateStatus.PendingReview)
            throw new InvalidOperationException(
                $"Template is not pending review (status: {template.Status}).");

        template.Status = TemplateStatus.Draft;
        template.UpdatedAt = DateTime.UtcNow;

        var saved = await _dataStore.SaveTemplateAsync(template);
        _logger.LogInformation(
            "Author {Author} cancelled review for template {TemplateId} ({Name})",
            requesterId, saved.Id, saved.Name);
        return saved;
    }

    public async Task<TemplateValidationResult> ValidateTemplateAsync(VmTemplate template)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        // Required fields
        if (string.IsNullOrWhiteSpace(template.Name))
            errors.Add("Template name is required");

        if (string.IsNullOrWhiteSpace(template.Slug))
            errors.Add("Template slug is required");

        if (string.IsNullOrWhiteSpace(template.Category))
            errors.Add("Template category is required");

        if (string.IsNullOrWhiteSpace(template.Description))
            errors.Add("Template description is required");

        if (string.IsNullOrWhiteSpace(template.CloudInitTemplate))
            errors.Add("Cloud-init template is required");

        // Validate slug format (lowercase, alphanumeric, hyphens only)
        if (!string.IsNullOrWhiteSpace(template.Slug) &&
            !Regex.IsMatch(template.Slug, @"^[a-z0-9-]+$"))
        {
            errors.Add("Slug must be lowercase alphanumeric with hyphens only");
        }

        // Check for duplicate slug
        if (!string.IsNullOrWhiteSpace(template.Slug))
        {
            var existing = await _dataStore.GetTemplateBySlugAsync(template.Slug);
            if (existing != null && existing.Id != template.Id && existing.Id != template.ParentTemplateId)
            {
                errors.Add($"Slug '{template.Slug}' is already in use");
            }
        }

        // Validate author name not reserved (for community templates)
        if (template.IsCommunity && !string.IsNullOrWhiteSpace(template.AuthorName) &&
            ReservedAuthorNames.Contains(template.AuthorName))
        {
            errors.Add($"Author name '{template.AuthorName}' is reserved");
        }

        // Validate pricing
        if (template.PricingModel == TemplatePricingModel.PerDeploy)
        {
            if (template.TemplatePrice <= 0)
                errors.Add("Paid templates must have a price greater than 0");

            if (template.TemplatePrice > 1000)
                errors.Add("Template price cannot exceed 1000 credits");
        }

        foreach (var rules in new[] { template.MinimumSpec?.Constraints, template.RecommendedSpec?.Constraints })
        {
            if (rules is not { Count: > 0 }) continue;
            if (_constraints.ValidateSet(rules) is { } error) errors.Add($"Placement rules: {error}");
            else foreach (var rule in rules) rule.NormalizeValue(); // for MongoDB
        }

        // Validate specifications
        if (template.MinimumSpec == null)
        {
            errors.Add("Minimum specification is required");
        }
        else
        {
            if (template.MinimumSpec.VirtualCpuCores < 1 || template.MinimumSpec.VirtualCpuCores > 32)
                errors.Add("Minimum CPU cores must be between 1 and 32");

            if (template.MinimumSpec.MemoryBytes < 256L * 1024 * 1024) // 256 MB
                errors.Add("Minimum memory must be at least 256 MB");

            if (template.MinimumSpec.DiskBytes < 1L * 1024 * 1024 * 1024) // 1 GB
                errors.Add("Minimum disk must be at least 1 GB");
        }

        if (template.RecommendedSpec == null)
        {
            warnings.Add("Recommended specification not provided");
        }
        else
        {
            if (template.RecommendedSpec.VirtualCpuCores < 1 || template.RecommendedSpec.VirtualCpuCores > 32)
                errors.Add("Recommended CPU cores must be between 1 and 32");

            if (template.RecommendedSpec.MemoryBytes < 256L * 1024 * 1024)
                errors.Add("Recommended memory must be at least 256 MB");

            // Recommended should be >= minimum
            if (template.MinimumSpec != null)
            {
                if (template.RecommendedSpec.VirtualCpuCores < template.MinimumSpec.VirtualCpuCores)
                    errors.Add("Recommended CPU cores must be >= minimum");

                if (template.RecommendedSpec.MemoryBytes < template.MinimumSpec.MemoryBytes)
                    errors.Add("Recommended memory must be >= minimum");

                if (template.RecommendedSpec.DiskBytes < template.MinimumSpec.DiskBytes)
                    errors.Add("Recommended disk must be >= minimum");

                // A deploy without a custom spec gets the recommended tier unchecked.
                if (!QualityTierComparison.MeetsFloor(template.RecommendedSpec.QualityTier, template.MinimumSpec.QualityTier))
                    errors.Add("Recommended quality tier must not be worse than the minimum");
            }
        }

        // Validate cloud-init YAML
        if (!string.IsNullOrWhiteSpace(template.CloudInitTemplate))
        {
            if (!template.CloudInitTemplate.TrimStart().StartsWith("#cloud-config"))
            {
                warnings.Add("Cloud-init template should start with '#cloud-config'");
            }

            CheckCommands("Cloud-init", template.CloudInitTemplate);
        }

        if (template.UpgradeScript?.Length > VmTemplate.LongestUpgradeScript)
            errors.Add($"The upgrade script is longer than {VmTemplate.LongestUpgradeScript / 1024} KB");
        if (!string.IsNullOrWhiteSpace(template.UpgradeScript))
            CheckCommands("The upgrade script", template.UpgradeScript);

        void CheckCommands(string what, string commands)
        {
            // Check for suspicious commands
            var suspiciousPatterns = new[]
            {
                @"rm\s+-rf\s+/",                   // Dangerous: Delete root filesystem
                @"dd\s+if=/dev/zero",              // Dangerous: Wipe disk
                @":\(\)\s*\{\s*:\|\:&\s*\};\s*:",  // Dangerous: Fork bomb
            };

            foreach (var pattern in suspiciousPatterns)
            {
                if (Regex.IsMatch(commands, pattern, RegexOptions.IgnoreCase))
                {
                    errors.Add($"{what} contains potentially dangerous command matching pattern: {pattern}");
                }
            }

            // Check for curl/wget pipe to shell, but allow trusted domains
            var trustedDomains = new[]
            {
                "deb.nodesource.com",              // Node.js official
                "get.docker.com",                   // Docker official
                "code-server.dev",                  // code-server official
                "github.com/nvm-sh/nvm",           // nvm official
                "sh.rustup.rs",                     // Rust official
                "nixos.org",                        // Nix official
                "raw.githubusercontent.com",        // GitHub raw content
                "dl.k8s.io",                        // Kubernetes official
                "get.helm.sh",                      // Helm official
                "ollama.com",                       // Ollama official
                "nvidia.github.io"                  // NVIDIA Container Toolkit
            };

            // Find all curl|bash and wget|sh patterns
            var pipeToShellMatches = Regex.Matches(
                commands,
                @"(curl|wget)\s+.*?\|\s*(bash|sh)",
                RegexOptions.IgnoreCase);

            foreach (Match match in pipeToShellMatches)
            {
                var command = match.Value;
                var isTrusted = trustedDomains.Any(domain =>
                    command.Contains(domain, StringComparison.OrdinalIgnoreCase));

                if (!isTrusted)
                {
                    // Warn for community templates, block for platform
                    if (template.IsCommunity)
                    {
                        warnings.Add($"{what} contains download-and-execute from unverified source: {command}");
                    }
                    else
                    {
                        errors.Add($"{what} contains untrusted download-and-execute command: {command}. " +
                                  $"Only commands from trusted domains are allowed.");
                    }
                }
            }
        }

        // Validate ports
        foreach (var port in template.ExposedPorts)
        {
            if (port.Port < 1 || port.Port > 65535)
                errors.Add($"Invalid port number: {port.Port}");

            if (string.IsNullOrWhiteSpace(port.Description))
                warnings.Add($"Port {port.Port} has no description");
        }

        // Validate cost estimate
        if (template.EstimatedCostPerHour < 0)
            errors.Add("Estimated cost cannot be negative");

        if (template.EstimatedCostPerHour == 0)
            warnings.Add("Estimated cost per hour is not set");

        // Validate variables: names must be non-empty and unique within the
        // template. Same check applied to both create and update paths.
        if (template.Variables.Count > 0)
        {
            var seenVarNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var v in template.Variables)
            {
                if (string.IsNullOrWhiteSpace(v.Name))
                {
                    errors.Add("Variable name is required");
                    continue;
                }

                if (!seenVarNames.Add(v.Name))
                    errors.Add(
                        $"Duplicate variable name '{v.Name}'. " +
                        "Variable names must be unique within a template.");
            }
        }

        return new TemplateValidationResult
        {
            IsValid = errors.Count == 0,
            Errors = errors,
            Warnings = warnings
        };
    }


    // ════════════════════════════════════════════════════════════════════════
    // Deployment Helpers
    // ════════════════════════════════════════════════════════════════════════

    public async Task<CreateVmRequest> BuildVmRequestFromTemplateAsync(
        string templateId,
        string vmName,
        VmSpec? customSpec = null,
        Dictionary<string, string>? environmentVariables = null,
        string? targetArchitecture = null)
    {
        var template = await GetTemplateByIdAsync(templateId);
        if (template == null)
        {
            throw new ArgumentException($"Template not found: {templateId}");
        }

        // Use custom spec or template's recommended spec
        var spec = customSpec ?? template.RecommendedSpec ?? template.MinimumSpec;

        // Apply template defaults when using template spec (not custom)
        if (customSpec == null)
        {
            spec.BandwidthTier = template.DefaultBandwidthTier;

            // Apply template's default GPU mode to the spec if not already set
            if (spec.GpuMode == GpuMode.None && template.DefaultGpuMode != GpuMode.None)
            {
                spec.GpuMode = template.DefaultGpuMode;
            }
        }

        // Merge environment variables (template defaults + user overrides)
        var mergedEnvVars = new Dictionary<string, string>(template.DefaultEnvironmentVariables);
        if (environmentVariables != null)
        {
            foreach (var kvp in environmentVariables)
            {
                mergedEnvVars[kvp.Key] = kvp.Value;
            }
        }

        // Inject artifact URL variables if the template has artifacts.
        // Architecture is resolved from the template spec (amd64 is the default
        // for x86-64 nodes; arm64 is set explicitly for ARM deployments).
        if (template.Artifacts.Count > 0 && targetArchitecture is not null)
        {
            var artifactVars = ResolveArtifactVariables(template, targetArchitecture);
            foreach (var (key, value) in artifactVars)
                mergedEnvVars.TryAdd(key, value);
        }

        _logger.LogInformation(
            "Building VM request from template {TemplateName} for VM {VmName}",
            template.Name, vmName);

        return new CreateVmRequest(
            Name: vmName,
            Spec: spec,
            Category: VmCategory.Tenant,
            Role: VmRole.General,
            NodeId: null,
            Labels: null,
            TemplateId: templateId,
            EnvironmentVariables: mergedEnvVars
        );
    }

    /// <summary>
    /// Verify all artifacts on a template at publish time.
    ///
    /// For HTTPS artifacts: fetches the URL and verifies SHA256.
    /// For data: artifacts: decodes the base64 payload and verifies SHA256.
    ///
    /// Enforces:
    ///   - Binary artifacts must use HTTPS (never data: URIs).
    ///   - Per-artifact inline size limit (TemplateArtifact.MaxInlineArtifactBytes).
    ///   - Total inline size limit per template (TemplateArtifact.MaxTotalInlineBytes).
    ///   - Artifact names must be unique within the template.
    /// </summary>
    private async Task VerifyArtifactsAsync(VmTemplate template, CancellationToken ct)
    {
        // ── Name uniqueness ─────────────────────────────────────────────────
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var artifact in template.Artifacts)
        {
            if (!names.Add(artifact.Name))
                throw new ArgumentException(
                    $"Duplicate artifact name '{artifact.Name}' in template '{template.Slug}'. " +
                    "Artifact names must be unique within a template.");
        }

        // ── Per-artifact verification ────────────────────────────────────────
        long totalInlineBytes = 0;

        foreach (var artifact in template.Artifacts)
        {
            if (string.IsNullOrWhiteSpace(artifact.Sha256))
                throw new ArgumentException(
                    $"Artifact '{artifact.Name}' is missing Sha256.");

            if (artifact.IsInline)
            {
                await VerifyInlineArtifactAsync(artifact, ref totalInlineBytes);
            }
            else
            {
                await VerifyExternalArtifactAsync(artifact, ct);
            }
        }

        // ── Total inline budget ──────────────────────────────────────────────
        if (totalInlineBytes > TemplateArtifact.MaxTotalInlineBytes)
            throw new ArgumentException(
                $"Total inline attachment size {totalInlineBytes / 1024 / 1024.0:F1} MB " +
                $"exceeds the per-template limit of " +
                $"{TemplateArtifact.MaxTotalInlineBytes / 1024 / 1024} MB. " +
                "Move larger assets to an external HTTPS URL.");
    }

    private static Task VerifyInlineArtifactAsync(
        TemplateArtifact artifact,
        ref long totalInlineBytes)
    {
        // Compiled binaries must always use external HTTPS hosting.
        if (artifact.Type == ArtifactType.Binary)
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' is type Binary and cannot use a data: URI. " +
                "Compiled binaries must be hosted externally (GitHub Releases, S3, CDN) " +
                "and registered with an HTTPS SourceUrl.");

        // Parse and decode the data: URI.
        var commaIndex = artifact.SourceUrl.IndexOf(',');
        if (commaIndex < 0)
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' has a malformed data: URI — no comma separator.");

        var header = artifact.SourceUrl[..commaIndex];
        if (!header.Contains(";base64", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' data: URI must use base64 encoding " +
                "(e.g., data:text/x-sh;base64,...).");

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(artifact.SourceUrl[(commaIndex + 1)..].Trim());
        }
        catch (FormatException)
        {
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' data: URI contains invalid base64.");
        }

        // Per-artifact size limit.
        if (bytes.Length > TemplateArtifact.MaxInlineArtifactBytes)
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' decoded size {bytes.Length / 1024 / 1024.0:F1} MB " +
                $"exceeds the per-artifact inline limit of " +
                $"{TemplateArtifact.MaxInlineArtifactBytes / 1024 / 1024} MB. " +
                "Host larger files externally and register with an HTTPS SourceUrl.");

        // Verify SHA256 of decoded bytes.
        var actualHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

        if (!string.Equals(actualHash, artifact.Sha256.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' SHA256 mismatch. " +
                $"Declared: {artifact.Sha256[..12]}, " +
                $"Actual (decoded bytes): {actualHash[..12]}. " +
                "Recompute SHA256 of the decoded file content and update the Sha256 field.");

        // Update SizeBytes to the decoded size (author may have provided 0 or base64 size).
        artifact.SizeBytes = bytes.Length;

        totalInlineBytes += bytes.Length;
        return Task.CompletedTask;
    }

    private async Task VerifyExternalArtifactAsync(
        TemplateArtifact artifact,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(artifact.SourceUrl))
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' is missing SourceUrl.");

        if (!Uri.TryCreate(artifact.SourceUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != "https")
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' SourceUrl must be HTTPS: {artifact.SourceUrl}");

        _logger.LogInformation(
            "Verifying external artifact '{Name}' at {Url}",
            artifact.Name, artifact.SourceUrl);

        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var response = await client.GetAsync(
            artifact.SourceUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var sha = System.Security.Cryptography.SHA256.Create();
        var hash = await sha.ComputeHashAsync(stream, ct);
        var actual = Convert.ToHexString(hash).ToLowerInvariant();

        if (!string.Equals(actual, artifact.Sha256.ToLowerInvariant(), StringComparison.Ordinal))
            throw new ArgumentException(
                $"Artifact '{artifact.Name}' SHA256 mismatch. " +
                $"Declared: {artifact.Sha256[..12]}, Actual: {actual[..12]}. " +
                "Update the Sha256 field to match the current bytes at SourceUrl.");

        // Stamp the verified size.
        if (response.Content.Headers.ContentLength.HasValue)
            artifact.SizeBytes = response.Content.Headers.ContentLength.Value;

        _logger.LogInformation(
            "✓ External artifact '{Name}' verified ({Sha256})",
            artifact.Name, artifact.Sha256[..12]);
    }

    public string SubstituteCloudInitVariables(
        string cloudInitTemplate,
        Dictionary<string, string> variables)
    {
        if (string.IsNullOrWhiteSpace(cloudInitTemplate))
            return cloudInitTemplate;

        var result = cloudInitTemplate;

        result = VariablePattern.Replace(result, match =>
        {
            var variableName = match.Groups[1].Value;
            if (variables.TryGetValue(variableName, out var value))
            {
                return value;
            }

            _logger.LogWarning("Variable {Variable} not found in substitution dictionary", variableName);
            return match.Value;
        });

        return result;
    }

    public Dictionary<string, string> GetAvailableVariables(VirtualMachine vm, Node? node = null)
    {
        var baseDomain = _ingressService.BaseDomain ?? "vms.decloud.app";
        var defaultSubdomain = vm.IngressConfig?.DefaultSubdomain ?? $"{vm.Id}.{baseDomain}";

        var variables = new Dictionary<string, string>
        {
            ["DECLOUD_VM_ID"] = vm.Id,
            ["DECLOUD_VM_NAME"] = vm.Name,
            ["DECLOUD_DOMAIN"] = defaultSubdomain,
            ["DECLOUD_VM_CREATED_AT"] = vm.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            ["DECLOUD_OWNER_ID"] = vm.OwnerId ?? "unknown"
        };

        variables["DECLOUD_CPU_CORES"] = vm.Spec.VirtualCpuCores.ToString();
        variables["DECLOUD_MEMORY_MB"] = (vm.Spec.MemoryBytes / (1024 * 1024)).ToString();
        variables["DECLOUD_DISK_GB"] = (vm.Spec.DiskBytes / (1024 * 1024 * 1024)).ToString();

        if (!string.IsNullOrEmpty(vm.Spec.WalletEncryptedPassword))
        {
            variables["DECLOUD_ENCRYPTED_PASSWORD"] = vm.Spec.WalletEncryptedPassword;
        }

        if (node != null)
        {
            variables["DECLOUD_NODE_ID"] = node.Id;
            variables["DECLOUD_NODE_REGION"] = node.Locality.Region ?? "unknown";
            variables["DECLOUD_NODE_ZONE"] = node.Locality.Zone ?? "unknown";
        }

        if (!string.IsNullOrEmpty(vm.NetworkConfig?.PrivateIp))
        {
            variables["DECLOUD_PRIVATE_IP"] = vm.NetworkConfig.PrivateIp;
        }

        if (!string.IsNullOrEmpty(vm.NetworkConfig?.PublicIp))
        {
            variables["DECLOUD_PUBLIC_IP"] = vm.NetworkConfig.PublicIp;
        }
        else if (node != null && !string.IsNullOrEmpty(node.PublicIp))
        {
            variables["DECLOUD_PUBLIC_IP"] = node.PublicIp;
        }

        return variables;
    }

    /// <summary>
    /// Build the ${ARTIFACT_URL:name} and ${ARTIFACT_SHA256:name} variable
    /// substitutions for artifacts in a template, filtered to the target
    /// architecture. Called from BuildVmRequestFromTemplateAsync when the
    /// template has artifacts.
    ///
    /// All artifact URLs resolve to the node agent's local cache endpoint
    /// (http://192.168.122.1:5100/api/artifacts/{sha256}) rather than the
    /// upstream SourceUrl. The VM never sees the upstream URL — it always
    /// fetches from the local cache, which the node agent has pre-verified.
    /// </summary>
    internal static Dictionary<string, string> ResolveArtifactVariables(
        VmTemplate template,
        string targetArchitecture) // "amd64" or "arm64"
    {
        var variables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var artifact in template.Artifacts)
        {
            // Skip arch-specific artifacts that don't match the target.
            // null Architecture means universal (scripts, configs, web assets).
            if (artifact.Architecture is not null &&
                !string.Equals(artifact.Architecture, targetArchitecture,
                    StringComparison.OrdinalIgnoreCase))
                continue;

            // Always resolve to local cache — VMs never see upstream URLs.
            variables[$"ARTIFACT_URL:{artifact.Name}"] =
                $"http://192.168.122.1:5100/api/artifacts/{artifact.Sha256}";

            variables[$"ARTIFACT_SHA256:{artifact.Name}"] = artifact.Sha256;
        }

        return variables;
    }


    // ════════════════════════════════════════════════════════════════════════
    // Statistics & Ratings
    // ════════════════════════════════════════════════════════════════════════

    public async Task IncrementDeploymentCountAsync(string templateId)
    {
        try
        {
            var success = await _dataStore.IncrementTemplateDeploymentCountAsync(templateId);
            if (!success)
            {
                _logger.LogWarning("Failed to increment deployment count for template: {TemplateId}", templateId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error incrementing deployment count for template: {TemplateId}", templateId);
        }
    }

    public async Task UpdateCategoryCountsAsync()
    {
        try
        {
            await _dataStore.UpdateCategoryCountsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating category counts");
        }
    }

    public async Task UpdateTemplateRatingsAsync(string templateId)
    {
        try
        {
            var (averageRating, totalReviews, distribution) =
                await _dataStore.GetRatingAggregateAsync("template", templateId);

            await _dataStore.SetTemplateRatingAsync(templateId, averageRating, totalReviews, distribution);

            _logger.LogInformation(
                "Updated ratings for template {TemplateId}: {Average}/5 ({Total} reviews)",
                templateId, averageRating, totalReviews);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error updating template ratings: {TemplateId}", templateId);
        }
    }
}