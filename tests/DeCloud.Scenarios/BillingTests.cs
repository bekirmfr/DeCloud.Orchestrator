using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Billing on the local stack, which bills every few seconds
/// (Billing__* settings in dev/compose.yml).
/// </summary>
[Collection(StackCollection.Name)]
public sealed class BillingTests
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public BillingTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task A_running_vm_is_billed_for_all_of_its_time()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        var runningSeen = DateTime.UtcNow;

        // A small VM costs well under 0.0001 USDC per few-second cycle, so each
        // cycle alone is too small to charge. The open period must carry over
        // until it is worth charging, not be thrown away cycle after cycle.
        List<JsonElement> usage = new();
        await Stack.Eventually("the VM's first usage record", TimeSpan.FromMinutes(3), async () =>
        {
            usage = await tenant.GetUsageAsync(vmId);
            return usage.Count > 0;
        });

        var billed = usage.Select(u => TimeSpan.Parse(u.GetProperty("duration").GetString()!))
                          .Aggregate(TimeSpan.Zero, (a, b) => a + b);
        var elapsed = DateTime.UtcNow - runningSeen;

        Assert.True(usage.All(u => u.GetProperty("cost").GetDecimal() > 0m), "usage with no cost");
        Assert.All(usage, AssertComputeChargeAddsUp);
        // Billed time covers the running time, minus at most the current open period.
        Assert.True(billed >= elapsed - TimeSpan.FromSeconds(20),
            $"billed {billed.TotalSeconds:0}s of about {elapsed.TotalSeconds:0}s running: time was dropped");

        // The charge comes off the tenant's balance.
        Assert.True(await tenant.GetBalanceAsync() < 25m, "balance did not go down");

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task Replication_is_billed_for_the_confirmed_blocks_only()
    {
        const int copies = 3;
        // Some 30 s after a replicated VM is ready, its simulated node reports 101 blocks,
        // of which two are the same, so 100 are stored (Sim:VmDiskBlocks). 1 MB each, at
        // Pricing:DefaultReplicationPerMbPerHour in appsettings.json.
        const decimal perHour = 100 * copies * 0.000001m;

        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        // Big enough that a charge is made on every billing cycle.
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4, replicationFactor: copies);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        List<JsonElement> usage = new();
        await Stack.Eventually("a charge for replication", TimeSpan.FromMinutes(3), async () =>
        {
            usage = await tenant.GetUsageAsync(vmId);
            return usage.Any(u => Replication(u) > 0m);
        });
        await tenant.DeleteVmAsync(vmId);

        Assert.All(usage, AssertComputeChargeAddsUp);
        // Nothing until the copies were confirmed, then exactly what is stored.
        Assert.Equal(0m, Replication(usage[^1])); // newest first
        Assert.All(usage.Where(u => Replication(u) > 0m), u =>
        {
            var hours = (decimal)TimeSpan.Parse(u.GetProperty("duration").GetString()!).TotalHours;
            Assert.Equal(perHour * hours, Replication(u), precision: 10);
        });
    }

    private static decimal Replication(JsonElement charge) =>
        charge.GetProperty("split").GetProperty("replication").GetDecimal();

    /// <summary>Every compute charge says what it is made of, and the parts are the whole.</summary>
    private static void AssertComputeChargeAddsUp(JsonElement charge)
    {
        Assert.Equal("Compute", charge.GetProperty("kind").GetString());

        var split = charge.GetProperty("split");
        decimal Part(string name) => split.GetProperty(name).GetDecimal();

        Assert.Equal(charge.GetProperty("cost").GetDecimal(),
            Part("cpu") + Part("memory") + Part("storage") + Part("bandwidth") + Part("gpu") + Part("replication"));
        // The small VM has CPU, memory, disk and a bandwidth tier, and no GPU.
        Assert.True(Part("cpu") > 0m && Part("memory") > 0m && Part("storage") > 0m && Part("bandwidth") > 0m,
            $"a resource was not charged: {split}");
        Assert.Equal(0m, Part("gpu"));
    }
}
