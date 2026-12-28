using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Reviews of marketplace resources (templates, nodes). Only who really used one can review
/// it, whatever became of the VM; authors can't review their own template. One review per
/// user and resource, which its writer can change.
/// </summary>
public interface IReviewService
{
    /// <summary>Saves the review, in place of an earlier one by the same reviewer.</summary>
    Task<MarketplaceReview> SubmitReviewAsync(MarketplaceReview review);
    Task<List<MarketplaceReview>> GetReviewsAsync(string resourceType, string resourceId, int limit = 50, int skip = 0);
    Task<MarketplaceReview?> GetUserReviewAsync(string resourceType, string resourceId, string reviewerId);

    /// <summary>Why this user can't review the resource, or null if they can.</summary>
    Task<string?> GetRefusalAsync(string resourceType, string resourceId, string reviewerId);
}

public class ReviewService : IReviewService
{
    private readonly DataStore _dataStore;
    private readonly ITemplateService _templateService;
    private readonly ILogger<ReviewService> _logger;

    public ReviewService(
        DataStore dataStore,
        ITemplateService templateService,
        ILogger<ReviewService> logger)
    {
        _dataStore = dataStore;
        _templateService = templateService;
        _logger = logger;
    }

    public async Task<MarketplaceReview> SubmitReviewAsync(MarketplaceReview review)
    {
        if (review.Rating < 1 || review.Rating > 5)
            throw new ArgumentException("Rating must be between 1 and 5");

        if (string.IsNullOrWhiteSpace(review.ResourceId))
            throw new ArgumentException("Resource ID is required");

        if (string.IsNullOrWhiteSpace(review.ReviewerId))
            throw new ArgumentException("Reviewer ID is required");

        if (await GetRefusalAsync(review.ResourceType, review.ResourceId, review.ReviewerId) is { } refusal)
            throw new UnauthorizedAccessException(refusal);

        if (await GetUserReviewAsync(review.ResourceType, review.ResourceId, review.ReviewerId) is { } earlier)
        {
            review.Id = earlier.Id;
            review.CreatedAt = earlier.CreatedAt;
        }

        var saved = await _dataStore.SaveReviewAsync(review);

        // The template carries its own average, for the lists.
        if (review.ResourceType == "template")
            await _templateService.UpdateTemplateRatingsAsync(review.ResourceId);

        _logger.LogInformation(
            "Review submitted: {ReviewId} for {ResourceType}/{ResourceId} by {ReviewerId} ({Rating}/5)",
            saved.Id, saved.ResourceType, saved.ResourceId, saved.ReviewerId, saved.Rating);

        return saved;
    }

    public async Task<List<MarketplaceReview>> GetReviewsAsync(
        string resourceType, string resourceId, int limit = 50, int skip = 0)
    {
        return await _dataStore.GetReviewsAsync(resourceType, resourceId, limit, skip);
    }

    public async Task<MarketplaceReview?> GetUserReviewAsync(
        string resourceType, string resourceId, string reviewerId)
    {
        return await _dataStore.GetReviewByReviewerAsync(resourceType, resourceId, reviewerId);
    }

    public async Task<string?> GetRefusalAsync(string resourceType, string resourceId, string reviewerId)
    {
        switch (resourceType)
        {
            case "template":
                if (await _templateService.GetTemplateByIdAsync(resourceId) is not { } template)
                    return "Template not found.";
                if (template.AuthorId == reviewerId)
                    return "You can't review your own template.";
                return await _dataStore.AnyVmEverAsync(v => v.OwnerId == reviewerId && v.TemplateId == resourceId)
                    ? null
                    : "You can write a review once you have deployed this template.";

            case "node":
                return await _dataStore.AnyVmEverAsync(v => v.OwnerId == reviewerId && v.NodeId == resourceId)
                    ? null
                    : "You can write a review once you have had a VM on this node.";

            default:
                throw new ArgumentException($"Unknown resource type: {resourceType}");
        }
    }
}
