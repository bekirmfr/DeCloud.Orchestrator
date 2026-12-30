using System.Text.Json;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>The server can go back to the release before, although the newer one has already saved records.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "ops")]
public sealed class OlderReleaseTests
{
    private readonly Stack _stack;
    public OlderReleaseTests(Stack stack) => _stack = stack;

    [Fact]
    public async Task The_orchestrator_starts_on_records_of_a_newer_release()
    {
        var tenant = await Tenant.ReadyWithCreditsAsync(_stack, 25m);
        var vmId = await tenant.CreateSmallVmAsync();

        await SimNodes.RestartOnRecordsOfNewerReleaseAsync(_stack);

        // The start read all VMs; a template is read from the database when it is asked for.
        Assert.Equal(vmId, (await tenant.GetVmAsync(vmId)).GetProperty("vm").GetProperty("id").GetString());
        using var api = tenant.Api();
        var templates = await Tenant.ReadAsync(await api.GetAsync("/api/marketplace/templates"), "list templates");
        Assert.NotEqual(0, templates.GetProperty("data").GetArrayLength());

        await tenant.DeleteVmAsync(vmId);
    }
}
