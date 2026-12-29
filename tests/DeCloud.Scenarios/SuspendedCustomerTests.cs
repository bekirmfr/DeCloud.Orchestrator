using System.Net;
using System.Net.Http.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// An administrator suspends a customer: their VMs stop and stay off. They can still
/// sign in to see their data, and are told that they are suspended, but not why.
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class SuspendedCustomerTests(Stack stack)
{
    private static readonly TimeSpan VmTimeout = TimeSpan.FromMinutes(3);

    [Theory]
    [InlineData("suspend", "unsuspend")]
    [InlineData("block", "unblock")]
    public async Task A_suspended_customer_can_look_but_not_run_vms(string suspend, string lift)
    {
        var customer = await Tenant.ReadyWithCreditsAsync(stack, 5m);
        var vmId = await customer.CreateSmallVmAsync();
        await customer.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);

        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        using var adminApi = admin.Api();
        const string reason = "secret-reason-of-this-test";
        async Task AsAdminAsync(string what) => await Tenant.ReadAsync(await adminApi.PostAsJsonAsync(
            $"/api/admin/compliance/{what}", new { wallet = customer.Address, source = 0, reason }), what);

        await AsAdminAsync(suspend);
        await customer.WaitForVmAsync(vmId, VmStatus.Stopped, VmTimeout);

        // With the login from before, and with a new one.
        await AssertRefusedAsync(await customer.TryStartVmAsync(vmId), reason);
        await customer.SignInAsync();
        await AssertRefusedAsync(await customer.TryStartVmAsync(vmId), reason);
        await AssertRefusedAsync(await admin.TryStartVmAsync(vmId), reason);

        using var api = customer.Api();
        var profile = (await Tenant.ReadAsync(await api.GetAsync("/api/user/me"), "profile")).GetProperty("data");
        Assert.Equal(1, profile.GetProperty("status").GetInt32()); // UserStatus.Suspended
        Assert.DoesNotContain(reason, profile.GetRawText());

        // Told once, also behind the bell.
        await AsAdminAsync(suspend);
        Assert.DoesNotContain(reason, Assert.Single(await customer.NoticesAboutAsync("account is suspended")));

        await AsAdminAsync(lift);
        Assert.Single(await customer.NoticesAboutAsync("account is active again"));
        await Tenant.ReadAsync(await customer.TryStartVmAsync(vmId), "start after the suspension");
        await customer.WaitForVmAsync(vmId, VmStatus.Running, VmTimeout);
        await customer.DeleteVmAsync(vmId);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage answer, string reason)
    {
        var body = await answer.Content.ReadAsStringAsync();
        Assert.True(answer.StatusCode == HttpStatusCode.Forbidden, $"HTTP {(int)answer.StatusCode} {body}");
        Assert.Contains("ACCOUNT_SUSPENDED", body);
        Assert.DoesNotContain(reason, body);
    }
}
