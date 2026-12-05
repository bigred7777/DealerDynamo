using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Security.Encryption;

/// <summary>
/// AES-256-GCM field encryption under the tenant's data key. Blob: <c>0x01 | nonce(12) | ciphertext | tag(16)</c>.
/// Associated data is UTF-8 <c>"{tenantId:N}|{purpose}"</c>, so a ciphertext moved to another tenant or column fails authentication.
/// Nonces are 96 random bits per encryption (never reused deliberately; at one key's realistic volume a collision is negligible,
/// and rotation bounds the number of messages per key).
/// </summary>
public sealed class AesGcmFieldEncryptor(DataKeyStore keys) : IFieldEncryptor
{
    private const byte Version = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public async Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, string plaintext, CancellationToken ct)
    {
        var batch = await EncryptManyAsync(tenantId, [new FieldPlaintext(purpose, plaintext)], ct);
        return new EncryptedValue(batch.Ciphertexts[0], batch.KeyId);
    }

    public async Task<EncryptedBatch> EncryptManyAsync(Guid tenantId, IReadOnlyList<FieldPlaintext> fields, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count == 0)
            throw new ArgumentException("At least one field is required.", nameof(fields));
        foreach (var f in fields)
        {
            Purposes.EnsureKnown(f.Purpose);
            ArgumentNullException.ThrowIfNull(f.Plaintext);
        }

        // One key lease for the whole batch: every ciphertext carries the same KeyId even if a rotation lands meanwhile.
        return await keys.UseActiveKeyAsync(tenantId, (keyId, dek) =>
        {
            var blobs = new byte[fields.Count][];
            for (var i = 0; i < fields.Count; i++)
                blobs[i] = Encrypt(dek, tenantId, fields[i].Purpose, fields[i].Plaintext);
            return new EncryptedBatch(keyId, blobs);
        }, ct);
    }

    public async Task<string> DecryptAsync(Guid tenantId, string purpose, EncryptedValue value, CancellationToken ct)
    {
        Purposes.EnsureKnown(purpose);
        ArgumentNullException.ThrowIfNull(value);
        var blob = value.Ciphertext ?? throw new CryptographicException("The value could not be decrypted.");
        if (blob.Length < 1 + NonceSize + TagSize || blob[0] != Version)
            throw new CryptographicException("The value could not be decrypted.");

        return await keys.UseKeyAsync(tenantId, value.KeyId, (_, dek) => Decrypt(dek, tenantId, purpose, blob), ct);
    }

    private static byte[] Encrypt(ReadOnlySpan<byte> dek, Guid tenantId, string purpose, string plaintext)
    {
        var data = Encoding.UTF8.GetBytes(plaintext);
        try
        {
            var blob = new byte[1 + NonceSize + data.Length + TagSize];
            blob[0] = Version;
            var nonce = blob.AsSpan(1, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(dek, TagSize);
            aes.Encrypt(nonce, data, blob.AsSpan(1 + NonceSize, data.Length), blob.AsSpan(1 + NonceSize + data.Length, TagSize), Aad(tenantId, purpose));
            return blob;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static string Decrypt(ReadOnlySpan<byte> dek, Guid tenantId, string purpose, byte[] blob)
    {
        var length = blob.Length - 1 - NonceSize - TagSize;
        var data = new byte[length];
        try
        {
            using var aes = new AesGcm(dek, TagSize);
            aes.Decrypt(blob.AsSpan(1, NonceSize), blob.AsSpan(1 + NonceSize, length), blob.AsSpan(1 + NonceSize + length, TagSize), data, Aad(tenantId, purpose));
            return StrictUtf8.GetString(data);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static byte[] Aad(Guid tenantId, string purpose) => Encoding.UTF8.GetBytes($"{tenantId:N}|{purpose}");
}
