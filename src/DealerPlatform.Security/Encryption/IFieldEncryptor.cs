namespace DealerPlatform.Security.Encryption;

/// <summary>Ciphertext blob (<c>0x01 | nonce(12) | ciphertext | tag(16)</c>) and the id of the data key that produced it (stored in the row's EncryptionKeyId).</summary>
public sealed record EncryptedValue(byte[] Ciphertext, string KeyId);

public sealed record FieldPlaintext(string Purpose, string Plaintext);

/// <summary>Ciphertexts, in input order, all produced by the one data key <see cref="KeyId"/>.</summary>
public sealed record EncryptedBatch(string KeyId, IReadOnlyList<byte[]> Ciphertexts);

public interface IFieldEncryptor
{
    /// <summary>
    /// Encrypts one value with the tenant's active key. Several fields of one row share a single EncryptionKeyId, so use
    /// <see cref="EncryptManyAsync"/> for those: separate calls could straddle a key rotation and return different key ids.
    /// </summary>
    Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, string plaintext, CancellationToken ct);

    /// <summary>Encrypts several fields under one active key, guaranteeing a single KeyId for the lot.</summary>
    Task<EncryptedBatch> EncryptManyAsync(Guid tenantId, IReadOnlyList<FieldPlaintext> fields, CancellationToken ct);

    /// <summary>Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the key, tenant or purpose does not match or the value was altered.</summary>
    Task<string> DecryptAsync(Guid tenantId, string purpose, EncryptedValue value, CancellationToken ct);
}
