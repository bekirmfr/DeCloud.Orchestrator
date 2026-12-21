namespace Orchestrator.Services.SystemVm;

/// <summary>
/// Seeds the system VM templates (relay, dht, blockstore) in the background and
/// keeps trying until it succeeds.
///
/// Seeding needs GitHub: the cloud-init files come from DeCloud.Builds and the
/// binary manifest is fetched and verified with cosign. It used to run once at
/// startup, so one failed fetch (a network blip, a GitHub hiccup) left an
/// orchestrator with an empty database with no system templates, and nodes could
/// not bring up any system VM, until someone restarted it. Seeding is idempotent
/// (it skips templates whose stored revision is current), and nodes pick up
/// templates that arrive later through the heartbeat's systemTemplatesPending
/// channel, so retrying until it succeeds is safe.
/// </summary>
public sealed class SystemVmTemplateSeedingService : BackgroundService
{
    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);

    private readonly IServiceProvider _services;
    private readonly ILogger<SystemVmTemplateSeedingService> _logger;

    public SystemVmTemplateSeedingService(
        IServiceProvider services,
        ILogger<SystemVmTemplateSeedingService> logger)
    {
        _services = services;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var delay = FirstRetryDelay;
        for (var attempt = 1; !stoppingToken.IsCancellationRequested; attempt++)
        {
            try
            {
                var seeder = _services.GetRequiredService<SystemVmTemplateSeeder>();
                await seeder.SeedAsync(stoppingToken);
                _logger.LogInformation("System VM templates seeded (attempt {Attempt})", attempt);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Seeding system VM templates failed (attempt {Attempt}); retrying in {Delay}. " +
                    "Nodes cannot start system VMs until this succeeds.",
                    attempt, delay);
            }

            await Task.Delay(delay, stoppingToken);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
        }
    }
}
