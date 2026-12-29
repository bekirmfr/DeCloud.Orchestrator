using MongoDB.Driver;
using Orchestrator.Models;

namespace Orchestrator.Services;

/// <summary>
/// A way to reach somebody who isn't looking at the app, such as email or SMS. To add one,
/// implement this and register it as <see cref="INoticeChannel"/>: <see cref="NoticeService"/>
/// then notes for every new notice where it has to go, and <see cref="NoticeSender"/> sends it.
/// Nothing that leads to a notice has to know about channels.
/// </summary>
public interface INoticeChannel
{
    /// <summary>Stored with the notices that still have to be sent, so it must stay the same.</summary>
    string Name { get; }

    /// <summary>Whether this notice goes out here, such as only the urgent ones. Asked once, must be quick.</summary>
    bool Takes(Notice notice);

    /// <summary>
    /// Sends it to the address that the wallet's owner has confirmed, and does nothing if there is
    /// none. Throws if it could not be sent: then it is tried again. After a restart at the wrong
    /// moment the same notice can come twice.
    /// </summary>
    Task SendAsync(Notice notice, CancellationToken ct);
}

/// <summary>
/// Only for tests and to see what would be sent: writes the notices to the server's log.
/// On with Notices:LogChannel.
/// </summary>
public sealed class LogNoticeChannel(ILogger<LogNoticeChannel> logger) : INoticeChannel
{
    public string Name => "log";
    public bool Takes(Notice notice) => true;

    public Task SendAsync(Notice notice, CancellationToken ct)
    {
        logger.LogInformation("Notice for {Wallet}: {Text}", notice.Wallet, notice.Text);
        return Task.CompletedTask;
    }
}

/// <summary>Sends notices through the channels they still wait for, and tries again what failed.</summary>
public sealed class NoticeSender(
    IMongoDatabase? database, IEnumerable<INoticeChannel> channels, ILogger<NoticeSender> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan SendPatience = TimeSpan.FromSeconds(30);

    // Later it is no news any more. It stays behind the bell.
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(1);

    private readonly Dictionary<string, INoticeChannel> _channels = channels.ToDictionary(c => c.Name);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (database == null || _channels.Count == 0) return;
        var notices = database.GetCollection<Notice>("notices");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = DateTime.UtcNow;
                foreach (var notice in await notices.Find(n => n.SendAt <= now)
                             .SortBy(n => n.SendAt).Limit(100).ToListAsync(stoppingToken))
                    await SendAsync(notices, notice, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Notices could not be sent; trying again");
            }
            await Task.Delay(Interval, stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
        }
    }

    private async Task SendAsync(IMongoCollection<Notice> notices, Notice notice, CancellationToken stopping)
    {
        var late = DateTime.UtcNow - notice.CreatedAt > GiveUpAfter;
        var failed = new List<string>();
        foreach (var name in notice.SendTo ?? [])
        {
            // One that was removed since has nobody to send it.
            if (late || !_channels.TryGetValue(name, out var channel)) continue;
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            patience.CancelAfter(SendPatience);
            try
            {
                await channel.SendAsync(notice, patience.Token);
            }
            catch (Exception ex) when (!stopping.IsCancellationRequested)
            {
                failed.Add(name);
                logger.LogWarning(ex, "Notice {Notice} could not be sent by {Channel}", notice.Id, name);
            }
        }
        if (late) logger.LogWarning("Notice {Notice} was not sent by {Channels} within a day", notice.Id, notice.SendTo);

        await notices.UpdateOneAsync(n => n.Id == notice.Id, failed.Count == 0
            ? Builders<Notice>.Update.Unset(n => n.SendTo).Unset(n => n.SendAt)
            : Builders<Notice>.Update.Set(n => n.SendTo, failed).Set(n => n.SendAt, DateTime.UtcNow + RetryAfter),
            cancellationToken: stopping);
    }
}
