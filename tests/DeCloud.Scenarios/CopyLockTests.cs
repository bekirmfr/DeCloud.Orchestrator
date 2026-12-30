using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using DeCloud.Shared.Utils;
using Xunit;

namespace DeCloud.Scenarios;

/// <summary>The owner's lock for the encrypted copies of their VMs.</summary>
[Collection(StackCollection.Name)]
[Trait("Recipe", "security")]
public sealed class CopyLockTests(Stack stack)
{
    [Fact]
    public async Task Owners_lock_is_kept_and_nobody_can_swap_it()
    {
        var tenant = new Tenant(stack);
        await tenant.SignInAsync();
        using var api = tenant.Api();
        async Task<HttpStatusCode> GiveAsync(byte[] publicKey) =>
            (await api.PutAsJsonAsync("/api/user/me/copy-public-key", new { publicKey })).StatusCode;
        async Task<bool> WalletOpensAsync() =>
            (await Tenant.ReadAsync(await api.GetAsync("/api/user/me"), "profile")).GetProperty("data").GetProperty("walletOpensCopies").GetBoolean();
        static byte[] NewKey()
        {
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return CopyKeyLock.PointOf(key);
        }

        Assert.False(await WalletOpensAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await GiveAsync(new byte[65]));
        var own = NewKey();
        Assert.Equal(HttpStatusCode.OK, await GiveAsync(own));
        Assert.True(await WalletOpensAsync());
        Assert.Equal(HttpStatusCode.OK, await GiveAsync(own));
        Assert.Equal(HttpStatusCode.Conflict, await GiveAsync(NewKey()));
    }
}
