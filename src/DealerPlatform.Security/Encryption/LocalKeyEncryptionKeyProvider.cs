using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Security.Encryption;

/// <summary>
/// Development/test KEK: a base64 32-byte key from configuration <c>Encryption:LocalKek</c> (environment variable
/// <c>Encryption__LocalKek</c>), wrapping with AES-256-GCM. Refuses to start without a valid key and in Production, where a
/// KMS-backed provider must be used. Wrapped layout: <c>0x01 | nonce(12) | ciphertext | tag(16)</c>, authenticated against the KEK id.
/// </summary>
public sealed class LocalKeyEncryptionKeyProvider : IKeyEncryptionKeyProvider, IDisposable
{
    public const string ConfigurationKey = "Encryption:LocalKek";
    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _kek;

    public LocalKeyEncryptionKeyProvider(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        if (environment.IsProduction())
            throw new InvalidOperationException("The local key-encryption key must not be used in Production; configure a KMS-backed IKeyEncryptionKeyProvider.");

        var configured = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(configured))
            throw new InvalidOperationException($"Configuration '{ConfigurationKey}' (environment variable 'Encryption__LocalKek') is required: a base64-encoded 32-byte key.");

        // The message never includes the configured value.
        byte[] key;
        try { key = Convert.FromBase64String(configured.Trim()); }
        catch (FormatException) { throw new InvalidOperationException($"Configuration '{ConfigurationKey}' is not valid base64."); }
        if (key.Length != 32)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException($"Configuration '{ConfigurationKey}' must decode to exactly 32 bytes.");
        }

        _kek = key;
        // Identifies the key without revealing it (a truncated hash of a uniformly random 256-bit key).
        KekId = "local-" + Convert.ToHexString(SHA256.HashData(_kek))[..16].ToLowerInvariant();
    }

    public string KekId { get; }

    public byte[] Wrap(byte[] dek, DataKeyContext context)
    {
        ArgumentNullException.ThrowIfNull(dek);
        ArgumentNullException.ThrowIfNull(context);
        var blob = new byte[1 + NonceSize + dek.Length + TagSize];
        blob[0] = Version;
        var nonce = blob.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(_kek, TagSize);
        aes.Encrypt(nonce, dek, blob.AsSpan(1 + NonceSize, dek.Length), blob.AsSpan(1 + NonceSize + dek.Length, TagSize), Aad(KekId, context));
        return blob;
    }

    public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
    {
        ArgumentNullException.ThrowIfNull(wrapped);
        ArgumentNullException.ThrowIfNull(context);
        if (!string.Equals(kekId, KekId, StringComparison.Ordinal))
            throw new CryptographicException("The data key was wrapped by a key-encryption key this provider does not hold.");
        if (wrapped.Length <= 1 + NonceSize + TagSize || wrapped[0] != Version)
            throw new CryptographicException("The wrapped data key is malformed.");

        var length = wrapped.Length - 1 - NonceSize - TagSize;
        var dek = new byte[length];
        try
        {
            using var aes = new AesGcm(_kek, TagSize);
            aes.Decrypt(wrapped.AsSpan(1, NonceSize), wrapped.AsSpan(1 + NonceSize, length), wrapped.AsSpan(1 + NonceSize + length, TagSize), dek, Aad(KekId, context));
            if (dek.Length != 32)
                throw new CryptographicException("The unwrapped data key has an invalid length.");
            return dek;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(dek);
            throw;
        }
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(_kek);

    private static byte[] Aad(string kekId, DataKeyContext context) => Encoding.UTF8.GetBytes($"dek-wrap|{kekId}|{context.Scope}|{context.KeyId}");
}
