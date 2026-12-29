using Microsoft.AspNetCore.SignalR;
using MongoDB.Bson;
using MongoDB.Driver;
using Nethereum.Util;
using Orchestrator.Hubs;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// What each wallet's owner should know, kept for 90 days in "notices" and shown behind the
/// bell. Telling somebody never stops the work that led to it: a failure is only logged.
/// </summary>
public sealed class NoticeService
{
    private const int Shown = 50;

    private readonly IMongoCollection<Notice>? _notices;
    private readonly DataStore _dataStore;
    private readonly List<INoticeChannel> _channels;
    private readonly IHubContext<OrchestratorHub> _hub;
    private readonly ILogger<NoticeService> _logger;
    private readonly AddressUtil _addr = new();

    public NoticeService(
        IMongoDatabase? database, DataStore dataStore, IEnumerable<INoticeChannel> channels,
        IHubContext<OrchestratorHub> hub, ILogger<NoticeService> logger)
    {
        _notices = database?.GetCollection<Notice>("notices");
        _dataStore = dataStore;
        _channels = channels.ToList();
        _hub = hub;
        _logger = logger;

        try
        {
            _notices?.Indexes.CreateMany(
            [
                new CreateIndexModel<Notice>(
                    Builders<Notice>.IndexKeys.Ascending(n => n.Wallet).Descending(n => n.CreatedAt)),
                new CreateIndexModel<Notice>(
                    Builders<Notice>.IndexKeys.Ascending(n => n.CreatedAt),
                    new CreateIndexOptions { ExpireAfter = TimeSpan.FromDays(90) }),
                new CreateIndexModel<Notice>(
                    Builders<Notice>.IndexKeys.Ascending(n => n.OfflineNodeId),
                    new CreateIndexOptions { Sparse = true }),
                new CreateIndexModel<Notice>(
                    Builders<Notice>.IndexKeys.Ascending(n => n.SendAt),
                    new CreateIndexOptions { Sparse = true }),
            ]);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not ensure notices indexes");
        }
    }

    /// <summary>
    /// Tell a wallet's owner something, once per <paramref name="occasion"/>. Returns whether it
    /// was new. The text is for the customer: it must not hold reasons only administrators may see.
    /// </summary>
    public async Task<bool> AddAsync(
        string? wallet, string occasion, VmMessageLevel level, string text, string link, string? offlineNodeId = null)
    {
        if (_notices == null || !_addr.IsValidEthereumAddressHexFormat(wallet)) return false;
        try
        {
            var owner = _addr.ConvertToChecksumAddress(wallet);
            var notice = new Notice
            {
                Id = $"{owner}|{occasion}",
                Wallet = owner,
                Level = level,
                Text = text,
                Link = link,
                CreatedAt = DateTime.UtcNow,
                OfflineNodeId = offlineNodeId,
            };
            if (_channels.Where(c => c.Takes(notice)).Select(c => c.Name).ToList() is { Count: > 0 } channels)
                (notice.SendTo, notice.SendAt) = (channels, notice.CreatedAt);

            var added = await _notices.UpdateOneAsync(
                n => n.Id == notice.Id, new BsonDocument("$setOnInsert", notice.ToBsonDocument()), new UpdateOptions { IsUpsert = true });
            if (added.UpsertedId == null) return false;

            await _hub.Clients.Group($"user:{owner}").SendAsync("NoticeAdded");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not tell {Wallet} about {Occasion}", wallet, occasion);
            return false;
        }
    }

    /// <summary>The same for every administrator.</summary>
    public async Task AddForAdminsAsync(string occasion, VmMessageLevel level, string text, string link)
    {
        foreach (var admin in _dataStore.Users.Values.Where(u => u.Roles.Contains("Admin")))
            await AddAsync(admin.Id, occasion, level, text, link);
    }

    /// <summary>The notices about nodes that were offline and whose owners don't know yet that they are back.</summary>
    public Task<List<Notice>> GetOpenOutagesAsync() =>
        _notices == null ? Task.FromResult(new List<Notice>()) : _notices.Find(n => n.OfflineNodeId != null).ToListAsync();

    public Task CloseOutageAsync(Notice outage) =>
        _notices!.UpdateOneAsync(n => n.Id == outage.Id, Builders<Notice>.Update.Unset(n => n.OfflineNodeId));

    public async Task<NoticesResponse> GetAsync(User user)
    {
        if (_notices == null) return new NoticesResponse([], 0);
        var newest = await _notices.Find(n => n.Wallet == user.Id)
            .SortByDescending(n => n.CreatedAt).Limit(Shown).ToListAsync();
        return new NoticesResponse(
            newest.Select(n => new NoticeView(n.Id, n.Level, n.Text, n.Link, n.CreatedAt)).ToList(),
            newest.Count(n => n.CreatedAt > (user.NoticesReadAt ?? DateTime.MinValue)));
    }

    /// <summary>Never moves back, and never past now: that would hide what is still to come.</summary>
    public async Task MarkReadAsync(User user, DateTime upTo)
    {
        upTo = upTo.ToUniversalTime();
        if (upTo > DateTime.UtcNow) upTo = DateTime.UtcNow;
        if (upTo <= user.NoticesReadAt) return;
        user.NoticesReadAt = upTo;
        await _dataStore.SaveUserAsync(user);
    }
}
