using System.Net.Http.Json;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>What the SSH box on a VM's page builds on. That a VM's SSH server answers there is tested in the lab.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class SshAccessTests(Stack stack)
{
    [Fact]
    public async Task Opening_ssh_gives_a_public_address_and_closing_it_takes_it_away()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(stack, 5m);
        using var api = tenant.Api();
        const string key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g";
        await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/user/me/ssh-keys", new { name = "laptop", publicKey = key }), "add key");
        var vmId = await tenant.CreateSmallVmAsync();
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await Stack.Eventually("the VM's address", TimeSpan.FromMinutes(1), async () =>
            (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("networkConfig").TryGetProperty("privateIp", out _));

        // The keys of the account are in the VM.
        Assert.Equal(key, (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("spec").GetProperty("sshPublicKey").GetString());

        async Task<JsonElement> AccessAsync() =>
            (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}/direct-access"), "direct access")).GetProperty("data");
        Assert.Empty((await AccessAsync()).GetProperty("portMappings").EnumerateArray());

        await Tenant.ReadAsync(await api.PostAsJsonAsync($"/api/vms/{vmId}/direct-access/quick-add", new { serviceName = "ssh" }), "open SSH");
        var access = await AccessAsync();
        var ssh = Assert.Single(access.GetProperty("portMappings").EnumerateArray().ToList());
        Assert.Equal(22, ssh.GetProperty("vmPort").GetInt32());
        Assert.InRange(ssh.GetProperty("publicPort").GetInt32(), 40000, 65535);
        Assert.Equal($"ssh -p {ssh.GetProperty("publicPort")} root@{access.GetProperty("host").GetString()}",
            ssh.GetProperty("connectionExample").GetString());
        Assert.NotEmpty(access.GetProperty("host").GetString()!);

        (await api.DeleteAsync($"/api/vms/{vmId}/direct-access/ports/22")).EnsureSuccessStatusCode();
        Assert.Empty((await AccessAsync()).GetProperty("portMappings").EnumerateArray());
        await tenant.DeleteVmAsync(vmId);
    }

    /// <summary>That passwords are then refused is tested in the lab, with real VMs.</summary>
    [Fact]
    public async Task Keys_only_is_refused_where_it_would_lock_the_owner_out()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(stack, 5m);
        using var api = tenant.Api();
        async Task<HttpResponseMessage> DeployAsync(string slug, object? customSpec = null)
        {
            var template = (await Tenant.ReadAsync(await api.GetAsync($"/api/marketplace/templates/{slug}"), slug)).GetProperty("data");
            return await api.PostAsJsonAsync($"/api/marketplace/templates/{template.GetProperty("id").GetString()}/deploy",
                new { vmName = "keys-only", customSpec, sshKeyOnly = true });
        }

        // Nobody could log in without a key.
        Assert.Contains("SSH_KEY_REQUIRED", await (await DeployAsync("platform-general")).Content.ReadAsStringAsync());

        const string key = "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8g";
        await Tenant.ReadAsync(await api.PostAsJsonAsync("/api/user/me/ssh-keys", new { name = "laptop", publicKey = key }), "add key");

        // This older template brings a setup of its own, which leaves the keys out.
        Assert.Contains("SSH_KEY_ONLY_UNAVAILABLE", await (await DeployAsync("code-server")).Content.ReadAsStringAsync());

        var small = new { virtualCpuCores = 1, memoryBytes = 1L << 30, diskBytes = 10L << 30 };
        var vmId = (await Tenant.ReadAsync(await DeployAsync("platform-general", small), "deploy"))
            .GetProperty("data").GetProperty("vmId").GetString()!;
        var spec = (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("spec");
        Assert.True(spec.GetProperty("sshKeyOnly").GetBoolean());
        await tenant.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        await tenant.DeleteVmAsync(vmId);
    }
}
