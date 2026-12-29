using System.Net.Http.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>A VM's password can be open to the internet, so it has to be long and random.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class VmPasswordTests(Stack stack)
{
    [Fact]
    public async Task Every_vm_gets_a_long_password_of_its_own()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(stack, 5m);
        using var api = tenant.Api();
        var passwords = new List<string>();
        foreach (var name in new[] { "scenario-password-1", "scenario-password-2" })
        {
            var spec = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30 };
            var vm = (await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/vms", new { name, spec }), "create VM")).GetProperty("data");
            passwords.Add(vm.GetProperty("password").GetString()!);
            await tenant.DeleteVmAsync(vm.GetProperty("vmId").GetString()!);
        }
        Assert.All(passwords, p => Assert.Matches("^[a-z2-9]{5}(-[a-z2-9]{5}){3}$", p));
        Assert.NotEqual(passwords[0], passwords[1]);
    }
}
