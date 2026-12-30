using DeCloud.Shared.Json;
using DeCloud.Shared.Models;
using NSec.Cryptography;
using Orchestrator.Models;
using Orchestrator.Persistence;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Orchestrator.Services.SystemVm;

// ============================================================
// Placement: src/Orchestrator/Services/SystemVm/ObligationStateGenerator.cs
// ============================================================

/// <summary>
/// Generates cryptographic identity state for system VM obligations.
/// Called once at obligation creation time (StateVersion == 0).
/// The generated state is stored on the MongoDB Node document and
/// delivered to the node agent via the registration response.
///
/// CRYPTOGRAPHY
/// ────────────
/// WireGuard keys:  X25519 (Curve25519 DH) via NSec.Cryptography.
/// Ed25519 keys:    Ed25519 signature keys via NSec.Cryptography,
///                  used as the libp2p peer identity.
/// PeerId:          Identity multihash of the Ed25519 protobuf-encoded
///                  public key, base58btc-encoded (libp2p standard).
/// Auth tokens:     32 cryptographically random bytes, base64url-encoded.
///
/// ADDRESSES
/// ─────────
/// Each relay gets a subnet that no other relay has (RelaySubnetLayout).
/// The DHT and BlockStore tunnel IPs here are a hash of the node ID and
/// used by nobody: those VMs get their address from the node's.
/// </summary>
public class ObligationStateGenerator
{
    private readonly ILogger<ObligationStateGenerator> _logger;

    // ── Subnet reservations ───────────────────────────────────────
    // DHT mesh:        10.30.0.0/16  — each DHT node gets a /32 in this space
    // BlockStore mesh: 10.40.0.0/16  — each BlockStore node gets a /32
    private const string DhtTunnelBase      = "10.30.0";
    private const string BlockStoreTunnelBase = "10.40.0";

    private readonly DataStore _dataStore;
    private readonly SemaphoreSlim _subnets = new(1, 1);
    /// <summary>Subnets given out since the start, and to which node: the caller has yet to save them.</summary>
    private readonly Dictionary<int, string> _given = [];

    public ObligationStateGenerator(DataStore dataStore, ILogger<ObligationStateGenerator> logger)
    {
        _dataStore = dataStore;
        _logger = logger;
    }

    // ----------------------------------------------------------------
    // Public API
    // ----------------------------------------------------------------

    /// <summary>
    /// Generate fresh identity state for <paramref name="role"/> on <paramref name="node"/>.
    /// Every call produces a new key pair — call only when StateVersion == 0.
    /// </summary>
    public async Task<ObligationStateBase> GenerateStateAsync(SystemVmRole role, Node node)
    {
        _logger.LogInformation(
            "Generating obligation state for role {Role} on node {NodeId}", role, node.Id);

        return role switch
        {
            SystemVmRole.Relay      => GenerateRelayState(await TakeRelaySubnetAsync(node)),
            SystemVmRole.Dht        => GenerateDhtState(node),
            SystemVmRole.BlockStore => GenerateBlockStoreState(node),
            _ => throw new ArgumentException($"No state generator for role: {role}", nameof(role))
        };
    }

    // ----------------------------------------------------------------
    // Per-role generators
    // ----------------------------------------------------------------

    private static RelayObligationState GenerateRelayState(int subnet)
    {
        var (wgPriv, wgPub) = GenerateWireGuardKeyPair();

        return new RelayObligationState
        {
            WireGuardPrivateKey = wgPriv,
            WireGuardPublicKey = wgPub,
            TunnelIp = $"10.20.{subnet}.254",
            RelaySubnet = RelaySubnetLayout.Cidr(subnet),
            AuthToken = GenerateAuthToken(),
            Version             = 1,
            UpdatedAt           = DateTime.UtcNow,
        };
    }

    private DhtObligationState GenerateDhtState(Node node)
    {
        var (edPriv, edPub, peerId) = GenerateEd25519KeyPair();
        var (wgPriv, wgPub)         = GenerateWireGuardKeyPair();

        // Prefer the CGNAT tunnel IP if this is a CGNAT node — the tunnel is already
        // allocated by RelayNodeService and must not be duplicated.
        var tunnelIp = node.CgnatInfo?.TunnelIp ?? AllocateDhtTunnelIp(node);

        return new DhtObligationState
        {
            Ed25519PrivateKeyBase64 = edPriv,
            PeerId                  = peerId,
            WireGuardPrivateKey     = wgPriv,
            WireGuardPublicKey      = wgPub,
            TunnelIp                = tunnelIp,
            AuthToken               = GenerateAuthToken(),
            Version                 = 1,
            UpdatedAt               = DateTime.UtcNow,
        };
    }

    private BlockStoreObligationState GenerateBlockStoreState(Node node)
    {
        var (edPriv, edPub, peerId) = GenerateEd25519KeyPair();
        var (wgPriv, wgPub)         = GenerateWireGuardKeyPair();

        return new BlockStoreObligationState
        {
            Ed25519PrivateKeyBase64 = edPriv,
            PeerId                  = peerId,
            WireGuardPrivateKey     = wgPriv,
            WireGuardPublicKey      = wgPub,
            TunnelIp                = AllocateBlockStoreTunnelIp(node),
            AuthToken               = GenerateAuthToken(),
            StorageQuotaBytes       = CalculateStorageQuota(node),
            Version                 = 1,
            UpdatedAt               = DateTime.UtcNow,
        };
    }

    // ----------------------------------------------------------------
    // Cryptographic key generation
    // ----------------------------------------------------------------

    /// <summary>
    /// Generate a WireGuard (X25519 / Curve25519) key pair.
    /// Returns (privateKeyBase64, publicKeyBase64).
    /// Keys are standard base64 — the format WireGuard reads from wg.conf.
    /// </summary>
    private static (string privateKey, string publicKey) GenerateWireGuardKeyPair()
    {
        var algorithm = KeyAgreementAlgorithm.X25519;
        using var key = Key.Create(algorithm, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport
        });

        var privBytes = key.Export(KeyBlobFormat.RawPrivateKey);
        var pubBytes  = key.PublicKey.Export(KeyBlobFormat.RawPublicKey);

        return (Convert.ToBase64String(privBytes), Convert.ToBase64String(pubBytes));
    }

    /// <summary>
    /// Generate an Ed25519 key pair for libp2p peer identity.
    /// Returns (privateKeyBase64, publicKeyBase64, peerId).
    ///
    /// PeerId encoding follows the libp2p spec:
    ///   1. Encode public key as protobuf KeyType=Ed25519 (36 bytes)
    ///   2. Wrap in identity multihash (code=0x00, since 36 ≤ 42 bytes)
    ///   3. Base58btc-encode the multihash (38 bytes → ~50-char string)
    ///
    /// The resulting PeerId is directly readable by go-libp2p's
    /// <c>peer.Decode()</c> and <c>loadOrCreateIdentity()</c> functions.
    /// </summary>
    private static (string privateKeyBase64, string publicKeyBase64, string peerId) GenerateEd25519KeyPair()
    {
        var algorithm = SignatureAlgorithm.Ed25519;
        using var key = Key.Create(algorithm, new KeyCreationParameters
        {
            ExportPolicy = KeyExportPolicies.AllowPlaintextExport
        });

        // NSec exports Ed25519 private key as 32-byte seed (not the 64-byte expanded form).
        // go-libp2p's loadOrCreateIdentity reads exactly this 32-byte seed format.
        var privBytes = key.Export(KeyBlobFormat.RawPrivateKey);   // 32 bytes
        var pubBytes  = key.PublicKey.Export(KeyBlobFormat.RawPublicKey); // 32 bytes

        var peerId = DerivePeerId(pubBytes);

        return (Convert.ToBase64String(privBytes), Convert.ToBase64String(pubBytes), peerId);
    }

    /// <summary>
    /// Derive a libp2p PeerId from a 32-byte Ed25519 public key.
    ///
    /// Encoding:
    ///   pubKeyProtobuf = [0x08, 0x01, 0x12, 0x20, ...32 bytes...] (36 bytes)
    ///   multihash      = [0x00, 0x24, ...36 bytes...] (identity multihash, 38 bytes)
    ///   peerId         = base58btc(multihash)
    /// </summary>
    private static string DerivePeerId(byte[] ed25519PublicKeyBytes)
    {
        // Protobuf encoding of libp2p PublicKey { KeyType=Ed25519(1), Data=pubkey }
        // Field 1 (KeyType): tag=0x08 (field 1, varint), value=0x01 (Ed25519)
        // Field 2 (Data):    tag=0x12 (field 2, length-delimited), length=0x20 (32)
        Span<byte> pubKeyProto = stackalloc byte[4 + ed25519PublicKeyBytes.Length];
        pubKeyProto[0] = 0x08;
        pubKeyProto[1] = 0x01;
        pubKeyProto[2] = 0x12;
        pubKeyProto[3] = (byte)ed25519PublicKeyBytes.Length; // 0x20
        ed25519PublicKeyBytes.CopyTo(pubKeyProto[4..]);

        // Identity multihash: varint(0x00), varint(length), data
        // 36 bytes ≤ 42 → identity multihash (no hashing)
        Span<byte> multihash = stackalloc byte[2 + pubKeyProto.Length];
        multihash[0] = 0x00; // identity multihash code
        multihash[1] = (byte)pubKeyProto.Length; // 0x24 = 36
        pubKeyProto.CopyTo(multihash[2..]);

        return Base58BtcEncode(multihash);
    }

    /// <summary>The Ed25519 public key inside a PeerId, or null if it has none.</summary>
    public static byte[]? PublicKeyOf(string peerId)
    {
        if (peerId.Length > 60) return null; // no Ed25519 one is longer
        var value = BigInteger.Zero;
        foreach (var c in peerId)
        {
            var digit = Base58Alphabet.IndexOf(c);
            if (digit < 0) return null;
            value = value * 58 + digit;
        }
        // The first byte of the multihash is 0x00, which a number doesn't show.
        var bytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        if (bytes.Length != 37 || !bytes.AsSpan(0, 5).SequenceEqual((ReadOnlySpan<byte>)[0x24, 0x08, 0x01, 0x12, 0x20])) return null;
        var key = bytes[5..];
        return DerivePeerId(key) == peerId ? key : null;
    }

    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    /// <summary>Minimal base58btc encoder (Bitcoin alphabet, big-endian).</summary>
    private static string Base58BtcEncode(ReadOnlySpan<byte> data)
    {
        int leadingZeros = 0;
        foreach (var b in data)
        {
            if (b != 0) break;
            leadingZeros++;
        }

        var intData = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var digits  = new List<int>();

        while (intData > 0)
        {
            intData = BigInteger.DivRem(intData, 58, out var rem);
            digits.Add((int)rem);
        }

        for (int i = 0; i < leadingZeros; i++)
            digits.Add(0);

        digits.Reverse();
        return new string(digits.Select(d => Base58Alphabet[d]).ToArray());
    }

    /// <summary>
    /// Generate a 32-byte cryptographically random auth token, base64url-encoded.
    /// </summary>
    private static string GenerateAuthToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    // ----------------------------------------------------------------
    // IP allocation (Phase 3 stubs — wired to pool allocation in Phase C)
    // ----------------------------------------------------------------

    /// <summary>
    /// A subnet that no other relay has. Two relays with the same one would get each other's
    /// traffic, so without a free one there is no relay.
    /// </summary>
    private async Task<int> TakeRelaySubnetAsync(Node node)
    {
        await _subnets.WaitAsync();
        try
        {
            var taken = (await _dataStore.GetAllNodesAsync())
                .Where(n => n.Id != node.Id)
                .Select(SubnetOf)
                .Concat(_given.Where(g => g.Value != node.Id).Select(g => g.Key))
                .ToHashSet();

            var subnet = SubnetOf(node) is var own && RelaySubnetLayout.IsSubnet(own) && !taken.Contains(own)
                ? own
                : RelaySubnetLayout.Subnets.FirstOrDefault(s => !taken.Contains(s));
            if (subnet == 0)
                throw new InvalidOperationException("No relay subnet is free");

            _given[subnet] = node.Id;
            return subnet;
        }
        finally
        {
            _subnets.Release();
        }
    }

    /// <summary>The subnet of a node's relay, or 0. The relay has it from its state; RelayInfo follows later.</summary>
    private static int SubnetOf(Node node)
    {
        var json = node.SystemVmObligations.FirstOrDefault(o => o.Role == SystemVmRole.Relay)?.StateJson;
        if (string.IsNullOrEmpty(json))
            return node.RelayInfo?.RelaySubnet ?? 0;

        var subnet = JsonSerializer.Deserialize<RelayObligationState>(json, JsonOptions.Wire)?.RelaySubnet;
        return subnet?.Split('.') is { Length: 4 } parts && int.TryParse(parts[2], out var number) ? number : 0;
    }

    /// <summary>
    /// Allocate a tunnel IP for a DHT node.
    /// Phase 3 stub — Phase C: wired to DhtNodeService tunnel pool.
    /// </summary>
    private static string AllocateDhtTunnelIp(Node node)
    {
        var slot = NodeIdToSlot(node.Id, max: 254);
        return $"{DhtTunnelBase}.{slot}";
    }

    /// <summary>
    /// Allocate a tunnel IP for a BlockStore node.
    /// Phase 3 stub — Phase C: wired to BlockStoreService tunnel pool.
    /// </summary>
    private static string AllocateBlockStoreTunnelIp(Node node)
    {
        var slot = NodeIdToSlot(node.Id, max: 254);
        return $"{BlockStoreTunnelBase}.{slot}";
    }

    /// <summary>
    /// Derive a stable 1-254 slot number from a node ID string.
    /// Uses SHA-256 so the mapping is deterministic and uniform.
    /// </summary>
    private static int NodeIdToSlot(string nodeId, int max)
    {
        var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(nodeId));
        return (int)(BitConverter.ToUInt16(hash, 0) % max) + 1;
    }

    // ----------------------------------------------------------------
    // Storage quota
    // ----------------------------------------------------------------

    /// <summary>
    /// What a node's block store has to offer: 5% of the storage the operator allocated
    /// to DeCloud, but at least 10 GB.
    /// </summary>
    private static long CalculateStorageQuota(Node node) => Math.Max(
        BlockStoreVmSpec.MinStorageBytes,
        (long)(node.AllocatedResources.StorageBytes * BlockStoreVmSpec.StorageDutyFraction));

    /// <summary>
    /// Bring the storage quota in line with the node's current allocation. The identity
    /// stays the same, only the version goes up, so the node fetches the state again.
    /// Returns true if it changed; the caller saves the node.
    /// </summary>
    public static bool RefreshStorageQuota(Node node)
    {
        var obligation = node.SystemVmObligations.FirstOrDefault(o => o.Role == SystemVmRole.BlockStore);
        if (string.IsNullOrEmpty(obligation?.StateJson) || node.AllocatedResources.StorageBytes <= 0)
            return false;

        var state = JsonSerializer.Deserialize<BlockStoreObligationState>(obligation.StateJson, JsonOptions.Wire)!;
        var quota = CalculateStorageQuota(node);
        if (state.StorageQuotaBytes == quota)
            return false;

        state.StorageQuotaBytes = quota;
        state.Version = obligation.StateVersion + 1;
        state.UpdatedAt = DateTime.UtcNow;
        obligation.StateJson = JsonSerializer.Serialize(state, JsonOptions.Wire);
        obligation.StateVersion = state.Version;
        return true;
    }
}
