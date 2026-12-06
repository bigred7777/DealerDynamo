namespace DealerPlatform.Security.Encryption;

/// <summary>Ciphertext blob (<c>0x01 | nonce(12) | ciphertext | tag(16)</c>) and the id of the data key that produced it (stored in the row's EncryptionKeyId).</summary>
public sealed record EncryptedValue(byte[] Ciphertext, string KeyId);

public sealed record FieldPlaintext(string Purpose, string Plaintext);

/// <summary>Ciphertexts, in input order, all produced by the one data key <see cref="KeyId"/>.</summary>
public sealed record EncryptedBatch(string KeyId, IReadOnlyList<byte[]> Ciphertexts);

/// <summary>
/// Field encryption under the tenant's data key. Every ciphertext is bound to a tenant, a purpose (the column) and a row id:
/// the associated data is <c>"{tenantId:N}|{purpose}|{rowId:N}"</c>, so a value copied to another tenant, another column or
/// another row fails to decrypt.
/// <para>
/// The row id is the stable id of the record the value describes, the same at encryption and every later decryption, and never
/// reused for another record: for <c>crm.CustomerSensitive</c> it is the row's <c>CustomerId</c> (1:1 with the customer), for
/// <c>fi.CreditApplication</c> the application's <c>Id</c>. <see cref="Guid.Empty"/> is refused.
/// </para>
/// <para>
/// Row binding was added (Plan 3 Task 4) before any ciphertext was written in any environment, so no stored value uses the
/// earlier two-part associated data and nothing needs migrating. The blob version byte stays 1.
/// </para>
/// </summary>
public interface IFieldEncryptor
{
    /// <summary>
    /// Encrypts one value with the tenant's active key, bound to <paramref name="rowId"/>. Several fields of one row share a single
    /// EncryptionKeyId, so use <see cref="EncryptManyAsync"/> for those: separate calls could straddle a key rotation and return
    /// different key ids.
    /// </summary>
    Task<EncryptedValue> EncryptAsync(Guid tenantId, string purpose, Guid rowId, string plaintext, CancellationToken ct);

    /// <summary>Encrypts several fields of the one row <paramref name="rowId"/> under one active key, guaranteeing a single KeyId for the lot.</summary>
    Task<EncryptedBatch> EncryptManyAsync(Guid tenantId, Guid rowId, IReadOnlyList<FieldPlaintext> fields, CancellationToken ct);

    /// <summary>
    /// Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the key, tenant, purpose or row id does not
    /// match or the value was altered.
    /// </summary>
    Task<string> DecryptAsync(Guid tenantId, string purpose, Guid rowId, EncryptedValue value, CancellationToken ct);
}
