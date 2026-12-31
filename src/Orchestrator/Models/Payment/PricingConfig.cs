namespace Orchestrator.Models.Payment;

/// <summary>
/// Platform pricing configuration loaded from appsettings.json.
/// Defines floor rates (minimums) and default rates for new nodes.
/// Node operators set their own rates above the floor.
///
/// The storage rate is charged for the disk of a VM on its node, and for its copies and
/// snapshots on the nodes that keep them (<see cref="Services.Payment.CopyPricing"/>).
/// </summary>
public class PricingConfig
{
    // ── Compute resource floor rates ─────────────────────────────────────────
    // Nodes cannot charge below these.
    public decimal FloorCpuPerHour { get; set; } = 0.005m;
    public decimal FloorMemoryPerGbPerHour { get; set; } = 0.0025m;
    public decimal FloorStoragePerGbPerHour { get; set; } = 0.00005m;

    // ── Compute resource default rates ───────────────────────────────────────
    // Applied to nodes that haven't set custom pricing.
    public decimal DefaultCpuPerHour { get; set; } = 0.01m;
    public decimal DefaultMemoryPerGbPerHour { get; set; } = 0.005m;
    public decimal DefaultStoragePerGbPerHour { get; set; } = 0.0001m;

    // ── GPU VRAM rates ────────────────────────────────────────────────────────
    // Applied per GB of GPU VRAM for both Passthrough and Proxied modes.
    // Passthrough: node's total GPU VRAM × rate (stamped by scheduler).
    // Proxied: VRAM quota reserved at scheduling time × rate.
    public decimal FloorGpuVramPerGbPerHour { get; set; } = 0.003m;
    public decimal DefaultGpuVramPerGbPerHour { get; set; } = 0.006m;

    // ── Bandwidth tier rates (platform-set, not operator-overridable) ─────────
    public decimal BandwidthBasicPerHour { get; set; } = 0.002m;       // 10 Mbps
    public decimal BandwidthStandardPerHour { get; set; } = 0.008m;    // 50 Mbps
    public decimal BandwidthPerformancePerHour { get; set; } = 0.020m; // 200 Mbps
    public decimal BandwidthUnmeteredPerHour { get; set; } = 0.040m;   // Unmetered
}