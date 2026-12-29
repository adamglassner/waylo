using System.Security.Cryptography;
using System.Text;

namespace RingHawk.Core;

/// <summary>
/// End-to-end encryption between people (see server/PROTOCOL.md, "Messages").
///
/// Every account has an identity key pair (ECDH on P-256). The public key is published to contacts; the private key
/// is stored on the server sealed with the account's data key, so only the account's own devices can open it.
///
/// Each conversation has a random 32-byte key per "epoch" (a new epoch when members change). A conversation key is
/// sent to each member in a <see cref="Box"/> that only that member's identity key can open. Messages and files are
/// sealed with AES-256-GCM using the conversation key (files: their own random key, kept inside the sealed message).
/// The server stores and forwards sealed data; it can't read messages, attachments, voicemail or group names.
/// </summary>
public static class E2E
{
    public const string IdentityAad = "rh-identity-v1";
    private const string BoxPrefix = "b1.";
    private const int SpkiLength = 91; // P-256 SubjectPublicKeyInfo, uncompressed point

    /// <summary>A new identity key pair: (public key, SPKI base64) and (private key, PKCS#8 bytes).</summary>
    public static (string PublicKey, byte[] PrivateKey) NewIdentity()
    {
        using var ec = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()), ec.ExportPkcs8PrivateKey());
    }

    public static string SealIdentity(byte[] dataKey, byte[] privateKey) => SyncCrypto.Seal(dataKey, privateKey, IdentityAad);
    public static byte[] OpenIdentity(byte[] dataKey, string sealedIdentity) => SyncCrypto.Open(dataKey, sealedIdentity, IdentityAad);

    /// <summary>Checks a published public key: base64 SPKI of a P-256 key.</summary>
    public static bool IsValidPublicKey(string? publicKey)
    {
        if (string.IsNullOrEmpty(publicKey) || publicKey.Length > 200) return false;
        try
        {
            using var ec = ECDiffieHellman.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out int read);
            return read == SpkiLength && ec.KeySize == 256;
        }
        catch { return false; }
    }

    /// <summary>
    /// Seals <paramref name="plaintext"/> so only the holder of <paramref name="recipientPublicKey"/>'s private key can
    /// open it: a fresh ephemeral key pair, ECDH, HKDF-SHA256(salt = ephemeral SPKI ‖ recipient SPKI, info "rh-box-v1"),
    /// AES-256-GCM. Format: "b1." + base64(ephemeral SPKI ‖ nonce ‖ ciphertext ‖ tag).
    /// </summary>
    public static string Box(string recipientPublicKey, byte[] plaintext, string aad, ECDiffieHellman? ephemeral = null, byte[]? nonce = null)
    {
        byte[] recipientSpki = Convert.FromBase64String(recipientPublicKey);
        using var recipient = ECDiffieHellman.Create();
        recipient.ImportSubjectPublicKeyInfo(recipientSpki, out _);
        var eph = ephemeral ?? ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            byte[] ephSpki = eph.ExportSubjectPublicKeyInfo();
            byte[] key = BoxKey(eph.DeriveRawSecretAgreement(recipient.PublicKey), ephSpki, recipientSpki);
            byte[] sealedBytes = SyncCrypto.SealBytes(key, plaintext, aad, nonce);
            return BoxPrefix + Convert.ToBase64String([.. ephSpki, .. sealedBytes]);
        }
        finally
        {
            if (ephemeral == null) eph.Dispose();
        }
    }

    /// <summary>Opens a <see cref="Box"/> with the recipient's private key (PKCS#8).</summary>
    public static byte[] Unbox(byte[] privateKey, string boxed, string aad)
    {
        if (!boxed.StartsWith(BoxPrefix, StringComparison.Ordinal)) throw new CryptographicException("Unknown format.");
        byte[] all = Convert.FromBase64String(boxed[BoxPrefix.Length..]);
        if (all.Length < SpkiLength + 28) throw new CryptographicException("Too short.");
        using var me = ECDiffieHellman.Create();
        me.ImportPkcs8PrivateKey(privateKey, out _);
        using var eph = ECDiffieHellman.Create();
        eph.ImportSubjectPublicKeyInfo(all.AsSpan(0, SpkiLength), out _);
        byte[] key = BoxKey(me.DeriveRawSecretAgreement(eph.PublicKey), all[..SpkiLength], me.ExportSubjectPublicKeyInfo());
        return SyncCrypto.OpenBytes(key, all[SpkiLength..], aad);
    }

    private static byte[] BoxKey(byte[] shared, byte[] ephSpki, byte[] recipientSpki) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: [.. ephSpki, .. recipientSpki], info: Encoding.UTF8.GetBytes("rh-box-v1"));

    // ----- Conversations -----

    public static string ConversationKeyAad(string conversationId, int epoch) => $"rh-convkey-v1:{conversationId}:{epoch}";
    public static string MessageAad(string conversationId, string messageId) => $"rh-msg-v1:{conversationId}:{messageId}";
    public static string TitleAad(string conversationId) => $"rh-title-v1:{conversationId}";
    public static string BlobAad(string blobId) => $"rh-blob-v1:{blobId}";

    /// <summary>Wraps a conversation key for one member.</summary>
    public static string WrapConversationKey(string memberPublicKey, byte[] conversationKey, string conversationId, int epoch) =>
        Box(memberPublicKey, conversationKey, ConversationKeyAad(conversationId, epoch));

    public static byte[] UnwrapConversationKey(byte[] privateKey, string wrapped, string conversationId, int epoch) =>
        Unbox(privateKey, wrapped, ConversationKeyAad(conversationId, epoch));

    public static string SealMessage(byte[] conversationKey, string conversationId, string messageId, string json) =>
        SyncCrypto.Seal(conversationKey, Encoding.UTF8.GetBytes(json), MessageAad(conversationId, messageId));

    public static string OpenMessage(byte[] conversationKey, string conversationId, string messageId, string payload) =>
        Encoding.UTF8.GetString(SyncCrypto.Open(conversationKey, payload, MessageAad(conversationId, messageId)));

    public static string SealTitle(byte[] conversationKey, string conversationId, string title) =>
        SyncCrypto.Seal(conversationKey, Encoding.UTF8.GetBytes(title), TitleAad(conversationId));

    public static string OpenTitle(byte[] conversationKey, string conversationId, string sealedTitle) =>
        Encoding.UTF8.GetString(SyncCrypto.Open(conversationKey, sealedTitle, TitleAad(conversationId)));

    /// <summary>Seals a file with a new random key; the key goes inside the (sealed) message that shares it.</summary>
    public static (byte[] Sealed, byte[] FileKey) SealBlob(string blobId, byte[] contents)
    {
        byte[] fileKey = SyncCrypto.RandomBytes(32);
        return (SyncCrypto.SealBytes(fileKey, contents, BlobAad(blobId)), fileKey);
    }

    public static byte[] OpenBlob(byte[] fileKey, string blobId, byte[] sealedBytes) => SyncCrypto.OpenBytes(fileKey, sealedBytes, BlobAad(blobId));

    /// <summary>
    /// A safety number two people can compare (in person or on a call) to be sure no one swapped their keys:
    /// SHA-256 of both public keys in a fixed order, shown as 12 groups of 5 digits.
    /// </summary>
    public static string SafetyNumber(string publicKeyA, string publicKeyB)
    {
        var keys = new[] { publicKeyA, publicKeyB }.Order(StringComparer.Ordinal).ToArray();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes("rh-safety-v1:" + keys[0] + ":" + keys[1]));
        var groups = Enumerable.Range(0, 12).Select(i =>
        {
            uint v = BitConverter.ToUInt32(hash, (i * 2) % 28) ^ ((uint)hash[(i + 28) % 32] << 3);
            return (v % 100000).ToString("D5");
        });
        return string.Join(" ", groups);
    }

    /// <summary>A short id: 16 random bytes as lowercase hex.</summary>
    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
