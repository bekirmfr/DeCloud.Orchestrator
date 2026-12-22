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
    public async Task Copies_are_billed_as_confirmed_and_pay_the_node_that_holds_them()
    {
        // There are two nodes, so one copy: on the node that does not run the VM.
        const int copies = 1;
        // Some 30 s after a replicated VM is ready, its simulated node reports 2001 blocks,
        // of which two are the same, so 2000 are stored (Sim:VmDiskBlocks in dev/compose.yml).
        // 1 MB each, at Pricing:DefaultReplicationPerMbPerHour in appsettings.json.
        const decimal perHour = 2000 * copies * 0.000001m;

        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        // Big enough that a charge is made on every billing cycle.
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4, replicationFactor: copies);
        var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        static bool IsReward(JsonElement charge) => charge.GetProperty("kind").GetString() == "StorageReward";
        static bool IsSettled(JsonElement charge) => charge.GetProperty("settled").GetBoolean();
        static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

        await Stack.Eventually("a storage reward to be settled", TimeSpan.FromMinutes(3), async () =>
            (await tenant.GetUsageAsync(vmId)).Any(u => IsReward(u) && IsSettled(u)));
        await tenant.DeleteVmAsync(vmId);

        List<JsonElement> usage = new();
        await Stack.Eventually("every charge to be settled", TimeSpan.FromMinutes(2), async () =>
            (usage = await tenant.GetUsageAsync(vmId)).All(IsSettled));
        var rewards = usage.Where(IsReward).ToList();
        var compute = usage.Where(u => !IsReward(u)).ToList();

        // Running the VM and keeping its copies are separate charges.
        Assert.All(compute, AssertComputeChargeAddsUp);
        Assert.All(compute, u => Assert.Equal(0m, Replication(u)));

        // Nothing until the copies were confirmed, then exactly what is stored.
        Assert.False(IsReward(usage[^1])); // newest first
        Assert.All(rewards, u =>
        {
            var hours = (decimal)TimeSpan.Parse(u.GetProperty("duration").GetString()!).TotalHours;
            // The start and end times are stored in whole milliseconds, so the duration can be off by one.
            const decimal perMillisecond = perHour / 3_600_000m;
            Assert.InRange(Cost(u), perHour * hours - perMillisecond, perHour * hours + perMillisecond);
            Assert.Equal(Cost(u), Replication(u));
        });

        // On the chain: the host was paid for running the VM, the other node for the copies.
        var hostWallet = await tenant.GetNodeWalletAsync(vm.GetProperty("nodeId").GetString()!);
        var paid = await _stack.GetPaymentsAsync(tenant.Address);
        Assert.Equal(2, paid.Count);
        var holder = paid.Keys.Single(w => !w.Equals(hostWallet, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(CutPerSettlement(compute), paid[paid.Keys.Single(w => w != holder)]);
        Assert.Equal(CutPerSettlement(rewards), paid[holder]);

        // One line per settlement and payee, cut to USDC's 6 decimals.
        static decimal CutPerSettlement(IEnumerable<JsonElement> charges) => charges
            .GroupBy(u => u.GetProperty("settlementTxHash").GetString())
            .Sum(g => Math.Round(g.Sum(Cost), 6, MidpointRounding.ToZero));
    }

    [Fact]
    public async Task A_vm_nobody_pays_for_is_stopped_after_a_warning_and_starts_again_after_a_deposit()
    {
        var tenant = await Tenant.ReadyWithDepositAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await tenant.SendWithdrawAllAsync();

        // The warning: the VM still runs, and says until when.
        DateTime? stopAt = null;
        await Stack.Eventually("the unpaid warning", TimeSpan.FromMinutes(1), async () =>
            (stopAt = UnpaidStopAt((await tenant.GetVmAsync(vmId)).GetProperty("vm"))) != null);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.Zero);

        // Stopped, but not before the time that was promised. After it, the node picks up
        // the stop with one heartbeat (every 20 s) and reports the VM shut off with a later one.
        var stopped = await tenant.WaitForVmAsync(
            vmId, VmStatus.Stopped, stopAt!.Value - DateTime.UtcNow + TimeSpan.FromMinutes(1));
        Assert.True(stopped.GetProperty("stoppedAt").GetDateTime() >= stopAt, "stopped before the deadline");

        // Auto-resume looks every 30 s for VMs that should be running: not this one.
        await Task.Delay(TimeSpan.FromSeconds(45));
        await tenant.WaitForVmAsync(vmId, VmStatus.Stopped, TimeSpan.Zero);

        // No start without money.
        var refused = await tenant.TryStartVmAsync(vmId);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("INSUFFICIENT_BALANCE", await refused.Content.ReadAsStringAsync());

        // After a deposit it starts, stays, and is paid for again; the unpaid time is not billed.
        await tenant.DepositAsync(5m);
        await Stack.Eventually("the deposit", TimeSpan.FromSeconds(30), async () => await tenant.GetBalanceAsync() > 4m);
        var restartedAt = DateTime.UtcNow;
        await Tenant.ReadAsync(await tenant.TryStartVmAsync(vmId), "start VM");
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Stack.Eventually("a charge after the restart", TimeSpan.FromMinutes(1), async () =>
            (await tenant.GetUsageAsync(vmId)).Any(u => u.GetProperty("createdAt").GetDateTime() > restartedAt));
        Assert.Null(UnpaidStopAt((await tenant.GetVmAsync(vmId)).GetProperty("vm")));

        var billed = (await tenant.GetUsageAsync(vmId))
            .Where(u => u.GetProperty("createdAt").GetDateTime() > stopAt)
            .Aggregate(TimeSpan.Zero, (sum, u) => sum + TimeSpan.Parse(u.GetProperty("duration").GetString()!));
        Assert.True(billed <= DateTime.UtcNow - restartedAt, $"billed {billed} for time nobody should pay for");

        await tenant.DeleteVmAsync(vmId);

        static DateTime? UnpaidStopAt(JsonElement vm) =>
            vm.GetProperty("billingInfo").TryGetProperty("unpaidStopAt", out var at) && at.ValueKind == JsonValueKind.String
                ? at.GetDateTime()
                : null;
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
