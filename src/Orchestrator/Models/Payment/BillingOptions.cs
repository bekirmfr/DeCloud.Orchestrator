namespace Orchestrator.Models.Payment;

/// <summary>
/// Timing of the billing loop ("Billing" configuration section). The defaults
/// are the production values; the local test stack sets them to seconds so a
/// billing scenario runs in under a minute.
/// </summary>
public sealed class BillingOptions
{
    /// <summary>How often every running VM is billed.</summary>
    public TimeSpan PeriodicInterval { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Wait after startup before the first periodic run.</summary>
    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Shortest period that is charged on its own. A shorter period is not
    /// dropped: it stays open and is charged together with the next cycle.
    /// A VM stop always charges whatever is open.
    /// </summary>
    public TimeSpan MinimumPeriod { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The owner of a running VM is warned once when their credit lasts less
    /// than this at the current usage. At zero the VM is stopped; its disk stays.
    /// Also how long the credit must last before a VM is created or started, or
    /// moved to a node that costs more (<see cref="Services.CreditLimit"/>).
    /// </summary>
    public TimeSpan LowCreditWarning { get; set; } = TimeSpan.FromHours(24);

    /// <summary>How often the chain is read for new credit purchases.</summary>
    public TimeSpan PurchaseScanInterval { get; set; } = TimeSpan.FromSeconds(30);
}
