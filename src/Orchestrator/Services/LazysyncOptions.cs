namespace Orchestrator.Services;

/// <summary>
/// Timing of the check that VM disk blocks have enough copies ("Lazysync"
/// configuration section). The defaults are the production values; the local
/// test stack sets them to seconds.
/// </summary>
public sealed class LazysyncOptions
{
    /// <summary>How often manifests that are due are checked.</summary>
    public TimeSpan AuditInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Wait after startup before the first check.</summary>
    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// How long to wait for what the nodes report about their copies. They do it about every
    /// five minutes, so this leaves time for two reports.
    /// </summary>
    public TimeSpan ReportPatience { get; set; } = TimeSpan.FromMinutes(12);
}
