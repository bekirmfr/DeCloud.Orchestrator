using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using DeCloud.Shared.Enums;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>
/// A customer downloads the image of their VM. The simulated nodes have no disks and make up
/// the content: that a real image starts elsewhere is for the network lab (dev/lab).
/// </summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "export")]
public sealed class ExportTests(Stack stack)
{
    [Fact]
    public async Task Only_the_owner_gets_the_image_whole_or_in_parts()
    {
        var owner = await Tenant.ReadyWithCreditsAsync(stack, 25m);
        var vmId = await owner.CreateSmallVmAsync();
        await owner.WaitForVmAsync(vmId, VmStatus.Running, TimeSpan.FromMinutes(3));
        using var api = owner.Api();
        var export = $"/api/vms/{vmId}/export";

        Assert.Equal("None", (await ExportAsync(api, vmId)).GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await api.PostAsync($"{export}/link", null)).StatusCode);
        // The Orchestrator calls a VM running once it is made; its node refuses until it has started.
        await Stack.Eventually("the VM to have started", TimeSpan.FromMinutes(1), async () =>
        {
            using var answer = await api.PostAsync(export, null);
            if (answer.StatusCode == HttpStatusCode.Conflict) return false;
            await Tenant.ReadAsync(answer, "export");
            return true;
        });
        JsonElement image = default;
        await Stack.Eventually("the image", TimeSpan.FromMinutes(1), async () =>
            (image = await ExportAsync(api, vmId)).GetProperty("state").GetString() == "Ready");

        // Nobody else, not even an administrator.
        var stranger = new Tenant(stack);
        await stranger.SignInAsync();
        var admin = Tenant.Admin(stack);
        await admin.SignInAsync();
        foreach (var other in new[] { stranger, admin })
        {
            using var theirs = other.Api();
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.GetAsync(export)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PostAsync(export, null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.PostAsync($"{export}/link", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await theirs.DeleteAsync(export)).StatusCode);
        }
        using var browser = stack.NewClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(export)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync($"{export}/file")).StatusCode);

        // The link needs no login, as a browser sends none with a download.
        var link = await LinkAsync(api, vmId);
        using var whole = await browser.GetAsync(link);
        Assert.Equal("attachment", whole.Content.Headers.ContentDisposition?.DispositionType);
        var content = await whole.Content.ReadAsByteArrayAsync();
        Assert.Equal(image.GetProperty("sizeBytes").GetInt64(), content.Length);
        Assert.Equal(image.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant());

        // One that broke off goes on, as browsers and curl do it.
        using var rest = new HttpRequestMessage(HttpMethod.Get, link);
        rest.Headers.Range = new RangeHeaderValue(content.Length - 1000, null);
        rest.Headers.IfRange = new RangeConditionHeaderValue(whole.Headers.ETag!);
        using var part = await browser.SendAsync(rest);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(content[^1000..], await part.Content.ReadAsByteArrayAsync());

        // Any change makes the link worthless. The first digit of its end is changed, so it still has the right form.
        var dot = link.LastIndexOf('.') + 1;
        var forged = link[..dot] + (link[dot] == '0' ? '1' : '0') + link[(dot + 1)..];
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync(forged)).StatusCode);

        // An old link never leads to a newer image.
        await Tenant.ReadAsync(await api.PostAsync(export, null), "export again");
        await Stack.Eventually("the second image", TimeSpan.FromMinutes(1), async () =>
            (await ExportAsync(api, vmId)).GetProperty("state").GetString() == "Ready");
        Assert.Equal(HttpStatusCode.Gone, (await browser.GetAsync(link)).StatusCode);

        // While a VM is held, its data goes nowhere.
        link = await LinkAsync(api, vmId);
        using var adminApi = admin.Api();
        await Tenant.ReadAsync(await adminApi.PostAsJsonAsync("/api/admin/compliance/suspend-vm", new { vmId, reason = "export test" }), "hold");
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync(link)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await api.PostAsync(export, null)).StatusCode);
        await Tenant.ReadAsync(await adminApi.PostAsJsonAsync("/api/admin/compliance/resume-vm", new { vmId, reason = "export test" }), "release");
        Assert.Single(await owner.NoticesAboutAsync("is no longer suspended"));

        // The image goes with the VM.
        await owner.DeleteVmAsync(vmId);
        Assert.Equal(HttpStatusCode.Gone, (await browser.GetAsync(link)).StatusCode);
    }

    private static async Task<JsonElement> ExportAsync(HttpClient api, string vmId) =>
        (await Tenant.ReadAsync(await api.GetAsync($"/api/vms/{vmId}/export"), "export state")).GetProperty("data");

    private static async Task<string> LinkAsync(HttpClient api, string vmId) =>
        (await Tenant.ReadAsync(await api.PostAsync($"/api/vms/{vmId}/export/link", null), "link")).GetProperty("data").GetProperty("url").GetString()!;
}
