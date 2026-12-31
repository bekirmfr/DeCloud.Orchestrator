using System.Collections.Concurrent;
using System.Security.Cryptography;
using DeCloud.Shared.Contracts;
using DeCloud.Shared.Enums;
using DeCloud.Shared.Utils;
using Orchestrator.Models;
using Orchestrator.Persistence;

namespace Orchestrator.Services;

/// <summary>
/// Who can open the encrypted copies of a VM. A node locks the key of the copies for this
/// orchestrator and for the VM's owner, and both locks travel with the copies: nothing about
/// them is stored here. To rebuild a VM, its new node sends the lock back to have it opened.
/// If this orchestrator can't open it, because its own key was lost, the owner does so on the
/// website.
///
/// CopyKeys:PrivateKey (PKCS#8, base64) is this orchestrator's key. Without one, copies aren't
/// encrypted. Whoever has it can open every copy: it needs a spare copy away from the server.
/// </summary>
public sealed class CopyKeyService(DataStore dataStore, NoticeService notices, IConfiguration configuration, ILogger<CopyKeyService> logger)
{
    private sealed record Waiting(LockedCopyKey Locked, CopyKey? Key);

    private readonly ECDiffieHellman? _own = Load(configuration["CopyKeys:PrivateKey"]);

    // By VM and key id, while a VM is rebuilt. After a restart the node asks again.
    private readonly ConcurrentDictionary<(string VmId, string KeyId), Waiting> _waiting = new();

    /// <summary>Null if copies aren't encrypted.</summary>
    public CopyLocks? LocksFor(VirtualMachine vm)
    {
        if (vm.Status == VmStatus.Running) Forget(vm.Id);
        if (_own == null) return null;
        dataStore.Users.TryGetValue(vm.OwnerId ?? "", out var owner);
        return new CopyLocks(CopyKeyLock.PointOf(_own), owner?.CopyPublicKey);
    }

    /// <summary>Opens a lock for the VM's node. Null if the owner has to do it, who is told.</summary>
    public async Task<CopyKey?> OpenAsync(VirtualMachine vm, LockedCopyKey locked)
    {
        if (_own != null)
            try
            {
                return new CopyKey(CopyKeyLock.Open(locked.Orchestrator, _own, LockedFor(vm)), ByOwner: false);
            }
            catch (CryptographicException)
            {
                logger.LogWarning("The copies of VM {VmId} are locked for another orchestrator key", vm.Id);
            }

        var waiting = _waiting.GetOrAdd((vm.Id, Convert.ToHexString(locked.KeyId)), new Waiting(locked, null));
        if (waiting.Key == null)
            await notices.AddAsync(vm.OwnerId, $"vm-copies-locked:{vm.Id}:{vm.ActiveCommandId}", VmMessageLevel.Warning,
                $"Your VM {vm.Name} can come back from its copies, but only your wallet can open them.", $"/vms/{vm.Id}");
        return waiting.Key;
    }

    /// <summary>The VM that the blocks were locked for: with a new VM from a snapshot, the one that it was taken of.</summary>
    public static string LockedFor(VirtualMachine vm) => vm.FromSnapshot?.VmId ?? vm.Id;

    /// <summary>What the owner has to open.</summary>
    public IReadOnlyList<LockedCopyKey> WaitingFor(string vmId) =>
        _waiting.Where(w => w.Key.VmId == vmId && w.Value is { Key: null, Locked.Owner: not null }).Select(w => w.Value.Locked).ToList();

    /// <summary>False if the VM isn't waiting for this key.</summary>
    public bool Opened(string vmId, byte[] key)
    {
        if (key.Length != CopyKeyLock.KeyBytes) return false;
        var id = (vmId, Convert.ToHexString(CopyKeyLock.IdOf(key)));
        return _waiting.TryGetValue(id, out var waiting) &&
               (waiting.Key != null || _waiting.TryUpdate(id, waiting with { Key = new CopyKey(key, ByOwner: true) }, waiting));
    }

    private void Forget(string vmId)
    {
        foreach (var id in _waiting.Keys.Where(k => k.VmId == vmId)) _waiting.TryRemove(id, out _);
    }

    private static ECDiffieHellman? Load(string? privateKey)
    {
        if (string.IsNullOrWhiteSpace(privateKey)) return null;
        var key = ECDiffieHellman.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKey), out _);
        _ = CopyKeyLock.FromPoint(CopyKeyLock.PointOf(key)); // the right curve, or the server doesn't start
        return key;
    }
}
