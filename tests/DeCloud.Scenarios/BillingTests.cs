using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// Billing on the local stack, which bills every few seconds
/// (Billing__* settings in dev/compose.yml).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "billing")]
public sealed class BillingTests : IAsyncLifetime
{
    private const decimal StoragePrice = 0.001024m; // much more than usual, so that there is something to charge soon
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);
    private readonly Stack _stack;
    public BillingTests(Stack stack) => _stack = stack;

    public Task InitializeAsync() => Task.CompletedTask;
    public Task DisposeAsync() => SimNodes.SetPricesAsync(_stack, new { }); // the defaults again

    [Fact]
    public async Task A_running_vm_is_billed_for_all_of_its_time()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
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

        // The charge comes off the tenant's credit.
        Assert.True(await tenant.GetBalanceAsync() < 25m, "credit did not go down");
        // 25 USDC lasts this VM for weeks: no warning.
        Assert.Null(BillingTime((await tenant.GetVmAsync(vmId)).GetProperty("vm"), "lowCreditWarnedAt"));

        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task Copies_are_billed_as_confirmed_and_pay_the_node_that_holds_them()
    {
        // There are two nodes, so one copy: on the node that does not run the VM.
        const int copies = 1;
        // Some 30 s after a replicated VM is ready, its simulated node reports 2001 blocks,
        // of which two are the same, so 2000 are stored (Sim:VmDiskBlocks in dev/compose.yml).
        // 1 MB each, at the node's storage price per GB.
        const decimal perHour = 2000 * copies * StoragePrice / 1024m;

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        // Big enough that a charge is made on every billing cycle.
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4, replicationFactor: copies);
        var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        // Set only now, so that it is the price of the copies alone: the VM keeps the one it was placed at.
        await SimNodes.SetPricesAsync(_stack, new { storagePerGbPerHour = StoragePrice });

        static bool IsReward(JsonElement charge) => charge.GetProperty("kind").GetString() == "StorageReward";
        static bool IsSettled(JsonElement charge) => charge.GetProperty("settled").GetBoolean();
        static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

        await _stack.EventuallySettled("a storage reward to be settled", TimeSpan.FromMinutes(3), async () =>
            (await tenant.GetUsageAsync(vmId)).Any(u => IsReward(u) && IsSettled(u)));

        // A node that asks more later doesn't get it for the copies that it keeps already.
        await SimNodes.SetPricesAsync(_stack, new { storagePerGbPerHour = StoragePrice * 10 });
        await Task.Delay(TimeSpan.FromSeconds(25)); // copies are checked every 10 s, and charged every 5 s
        await tenant.DeleteVmAsync(vmId);

        List<JsonElement> usage = new();
        await _stack.EventuallySettled("every charge to be settled", TimeSpan.FromMinutes(2), async () =>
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

        // On the chain: the host earned from running the VM, the other node from the copies,
        // each after the platform fee of 15%. A node's line may hold a little from other VMs too.
        var hostWallet = await tenant.GetNodeWalletAsync(vm.GetProperty("nodeId").GetString()!);
        var transactions = usage.Select(u => u.GetProperty("settlementTxHash").GetString()).ToHashSet();
        var additions = (await _stack.GetAdditionsAsync()).Where(a => transactions.Contains(a.TxHash)).ToList();
        Assert.All(additions, a => Assert.Equal(a.Amount, a.Parts.Sum()));
        var toHost = additions.Where(a => a.Payee.Equals(hostWallet, StringComparison.OrdinalIgnoreCase)).ToList();
        var toHolder = additions.Except(toHost).ToList();
        Assert.Single(toHolder.Select(a => a.Payee).Distinct());
        AssertPaid(compute, toHost.Sum(a => a.Amount - a.Parts[5]));
        AssertPaid(rewards, toHolder.Sum(a => a.Parts[5]));

        // Every part of a line is cut to USDC's 6 decimals.
        void AssertPaid(IEnumerable<JsonElement> charges, decimal paid)
        {
            var earned = charges.Sum(Cost) * 0.85m;
            Assert.InRange(paid, earned - 0.000009m * transactions.Count, earned + 0.001m);
        }
    }

    [Fact]
    public async Task A_price_rule_binds_the_vm_and_its_snapshots()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        using var api = tenant.Api();
        var atMost = new { target = "node.price.storage", @operator = "lte", value = 0.001 };
        var cheap = SimNodes.Containers[0];
        async Task<int> EligibleAsync() => (await Tenant.ReadAsync(await api.PostAsJsonAsync(
            "/api/vms/scheduling/preview", new { constraints = new[] { atMost } }), "preview")).GetProperty("data").GetProperty("eligible").GetInt32();

        await SimNodes.SetPricesAsync(_stack, new { storagePerGbPerHour = 0.002m });
        Assert.Equal(0, await EligibleAsync());
        await SimNodes.SetPriceAsync(_stack, cheap, new { });
        Assert.Equal(1, await EligibleAsync());

        var vmId = await tenant.CreateVmAsync(1, 1, 0, atMost);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        Assert.Equal(cheap, await ReplicationTests.HostOfAsync(vmId));
        // Only the other node could keep a snapshot, and it asks too much.
        using (var refused = await api.PostAsJsonAsync($"/api/vms/{vmId}/snapshots", new { name = "too dear", copies = 1 }))
            Assert.Contains("No other node that fits this VM", await refused.Content.ReadAsStringAsync());
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_relay_earns_its_part_of_what_the_node_behind_it_earns_and_the_customer_pays_the_same()
    {
        const decimal relayShare = 0.05m, afterFee = 0.85m; // Payment:RelayShareRatio, PlatformFeeRatio
        static bool IsRelay(JsonElement charge) => charge.GetProperty("kind").GetString() == "Relay";
        static decimal Cost(JsonElement charge) => charge.GetProperty("cost").GetDecimal();

        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        var host = (await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout)).GetProperty("nodeId").GetString()!;
        var relay = await tenant.GetOtherNodeAsync(host);
        try
        {
            await SimNodes.PutBehindRelayAsync(_stack, host, relay, behind: true);
            // It has a seat for every 10 Mbps of its line, not the 50 of a fast one.
            using (var http = _stack.NewClient())
            {
                var speed = (await http.GetFromJsonAsync<JsonElement>("/api/nodes/search")).GetProperty("data").EnumerateArray()
                    .Single(n => n.GetProperty("nodeId").GetString() == relay)
                    .GetProperty("capabilities").GetProperty("networkSpeed").GetProperty("slowerBitsPerSecond").GetInt64();
                var seats = (await http.GetFromJsonAsync<JsonElement>("/api/relay/mesh-status")).GetProperty("relays").EnumerateArray()
                    .Single(r => r.GetProperty("relay_id").GetString() == relay).GetProperty("capacity").GetInt64();
                Assert.InRange(seats, 1, 49);
                Assert.Equal(speed / 10_000_000, seats);
            }
            await _stack.EventuallySettled("the relay's part to be settled", TimeSpan.FromMinutes(3), async () =>
                (await tenant.GetUsageAsync(vmId)).Any(u => IsRelay(u) && u.GetProperty("settled").GetBoolean()));

            var usage = await tenant.GetUsageAsync(vmId);
            var forRelay = usage.Where(IsRelay).ToList();
            // Each comes out of one charge of the host, for the same time and the same resources.
            var ofHost = forRelay.Select(r => Assert.Single(usage, u => !IsRelay(u)
                && u.GetProperty("createdAt").GetDateTime() == r.GetProperty("createdAt").GetDateTime())).ToList();
            Assert.All(forRelay.Zip(ofHost), pair =>
            {
                var whole = Cost(pair.First) + Cost(pair.Second);
                Assert.InRange(Cost(pair.First), whole * relayShare - 0.000000001m, whole * relayShare);
                AssertChargeAddsUp(pair.First, "Relay");
                AssertComputeChargeAddsUp(pair.Second);
            });
            // The customer pays the VM's price, not more.
            var rate = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("billingInfo").GetProperty("hourlyRateCrypto").GetDecimal();
            Assert.All(forRelay.Zip(ofHost), pair =>
            {
                var hours = (decimal)TimeSpan.Parse(pair.First.GetProperty("duration").GetString()!).TotalHours;
                Assert.InRange(Cost(pair.First) + Cost(pair.Second), rate * hours - rate / 3_600_000m, rate * hours + rate / 3_600_000m);
            });

            // On the chain it is the relay's own part, for the operator of the relay.
            var relayWallet = await tenant.GetNodeWalletAsync(relay);
            var settled = forRelay.Where(u => u.GetProperty("settled").GetBoolean()).ToList();
            var transactions = settled.Select(u => u.GetProperty("settlementTxHash").GetString()).ToHashSet();
            var additions = (await _stack.GetAdditionsAsync()).Where(a => transactions.Contains(a.TxHash)).ToList();
            Assert.All(additions, a => Assert.Equal(a.Amount, a.Parts.Sum()));
            var paid = additions.Where(a => a.Payee.Equals(relayWallet, StringComparison.OrdinalIgnoreCase)).Sum(a => a.Parts[7]);
            var earned = settled.Sum(Cost) * afterFee;
            Assert.InRange(paid, earned - 0.000001m * transactions.Count, earned + 0.000009m * transactions.Count);
            Assert.All(additions, a => Assert.True(a.Parts[7] == 0m || a.Payee.Equals(relayWallet, StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            await SimNodes.PutBehindRelayAsync(_stack, host, relay, behind: false);
        }
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_node_without_a_working_relay_gets_no_new_vms_and_nobody_pays_or_earns()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        var host = (await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout)).GetProperty("nodeId").GetString()!;
        var relay = await tenant.GetOtherNodeAsync(host);
        async Task<int> ChargesAsync() => (await tenant.GetUsageAsync(vmId)).Count();
        await Stack.Eventually("the first charge", TimeSpan.FromMinutes(1), async () => await ChargesAsync() > 0);
        int charges;
        try
        {
            await SimNodes.PutBehindRelayAsync(_stack, host, relay, behind: true, relayWorks: false);
            await Stack.Eventually("billing to pause", TimeSpan.FromMinutes(1), async () =>
                (await SimNodes.OrchestratorLogAsync()).Contains($"VM {vmId}: pausing billing: Node has no working relay"));
            charges = await ChargesAsync();
            await Task.Delay(TimeSpan.FromSeconds(20)); // Four billing rounds.
            Assert.Equal(charges, await ChargesAsync());
            // The machine is fine and says so: the VM keeps running where it is.
            var vm = await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.Zero);
            Assert.Equal(host, vm.GetProperty("nodeId").GetString());
            // But it gets no new ones, which nobody could reach.
            using var api = tenant.Api();
            var refused = await api.PostAsJsonAsync("/api/vms", new
            {
                name = "no-relay", nodeId = host,
                spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30, replicationFactor = 0 },
            });
            Assert.Contains("no relay works for it", await refused.Content.ReadAsStringAsync());
        }
        finally
        {
            await SimNodes.PutBehindRelayAsync(_stack, host, relay, behind: false);
        }
        var back = DateTime.UtcNow;
        await Stack.Eventually("billing to go on", TimeSpan.FromMinutes(2), async () => await ChargesAsync() > charges);
        // The time without a relay is not charged afterwards.
        Assert.All((await tenant.GetUsageAsync(vmId)).Where(u => u.GetProperty("createdAt").GetDateTime() > back), u =>
            Assert.True(u.GetProperty("createdAt").GetDateTime() - TimeSpan.Parse(u.GetProperty("duration").GetString()!)
                > back - TimeSpan.FromSeconds(20)));
        await tenant.DeleteVmAsync(vmId);
    }

    [Fact]
    public async Task A_vm_is_warned_about_when_credit_gets_low_stopped_at_zero_and_starts_again_after_buying_credits()
    {
        // Credit for about two and a half minutes of this VM. The stack warns when less than two
        // are left (Billing__LowCreditWarning in dev/compose.yml), and needs as much to create it.
        const decimal credit = 0.0011m; // at 0.0255 per hour
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, credit);
        var vmId = await tenant.CreateVmAsync(cpuCores: 4, memoryGb: 4);
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        // The warning: the VM still runs.
        DateTime? warnedAt = null;
        await Stack.Eventually("the low credit warning", TimeSpan.FromMinutes(2), async () =>
        {
            var vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            warnedAt = BillingTime(vm, "lowCreditWarnedAt");
            Assert.Null(BillingTime(vm, "unpaidStopAt"));
            return warnedAt != null;
        });
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.Zero);

        // Stopped once the credit is used up, and not before. The node picks up the stop
        // with one heartbeat (every 20 s) and reports the VM shut off with a later one.
        var stopped = await tenant.WaitForVmAsync(vmId, VmStatus.Stopped, TimeSpan.FromMinutes(5));
        var stopAt = BillingTime(stopped, "unpaidStopAt");
        Assert.NotNull(stopAt);
        Assert.True(stopAt > warnedAt, "stopped without a warning first");
        var left = await tenant.GetBalanceAsync();
        Assert.InRange(left, 0m, 0.0002m); // less than one more charge
        Assert.Equal(credit - left, (await tenant.GetUsageAsync(vmId)).Sum(u => u.GetProperty("cost").GetDecimal()));

        // Behind the bell: one warning, and one that it is stopped.
        var (notices, unread) = await tenant.GetNoticesAsync();
        Assert.Equal(2, unread);
        Assert.Equal(["Your credit ran out", "Your credit lasts a"],
            notices.Select(n => n.GetProperty("text").GetString()![..19]));

        // Auto-resume looks every 30 s for VMs that should be running: not this one.
        await Task.Delay(TimeSpan.FromSeconds(45));
        await tenant.WaitForVmAsync(vmId, VmStatus.Stopped, TimeSpan.Zero);

        // No start without credit.
        var refused = await tenant.TryStartVmAsync(vmId);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("INSUFFICIENT_BALANCE", await refused.Content.ReadAsStringAsync());

        // With new credits it starts, stays, and is paid for again; the stopped time is not billed.
        await tenant.BuyCreditsAsync(5m);
        await Stack.Eventually("the credits", TimeSpan.FromSeconds(30), async () => await tenant.GetBalanceAsync() > 4m);
        var restartedAt = DateTime.UtcNow;
        await Tenant.ReadAsync(await tenant.TryStartVmAsync(vmId), "start VM");
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await Stack.Eventually("a charge after the restart", TimeSpan.FromMinutes(1), async () =>
            (await tenant.GetUsageAsync(vmId)).Any(u => u.GetProperty("createdAt").GetDateTime() > restartedAt));
        await Stack.Eventually("both notices to be gone", TimeSpan.FromSeconds(30), async () =>
        {
            var vm = (await tenant.GetVmAsync(vmId)).GetProperty("vm");
            return BillingTime(vm, "unpaidStopAt") == null && BillingTime(vm, "lowCreditWarnedAt") == null;
        });

        var billed = (await tenant.GetUsageAsync(vmId))
            .Where(u => u.GetProperty("createdAt").GetDateTime() > stopAt)
            .Aggregate(TimeSpan.Zero, (sum, u) => sum + TimeSpan.Parse(u.GetProperty("duration").GetString()!));
        Assert.True(billed <= DateTime.UtcNow - restartedAt, $"billed {billed} for time nobody should pay for");

        await tenant.DeleteVmAsync(vmId);
    }

    private static DateTime? BillingTime(JsonElement vm, string name) =>
        vm.GetProperty("billingInfo").TryGetProperty(name, out var at) && at.ValueKind == JsonValueKind.String
            ? at.GetDateTime()
            : null;

    private static decimal Replication(JsonElement charge) =>
        charge.GetProperty("split").GetProperty("replication").GetDecimal();

    /// <summary>Every compute charge says what it is made of, and the parts are the whole.</summary>
    private static void AssertComputeChargeAddsUp(JsonElement charge) => AssertChargeAddsUp(charge, "Compute");

    private static void AssertChargeAddsUp(JsonElement charge, string kind)
    {
        Assert.Equal(kind, charge.GetProperty("kind").GetString());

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
