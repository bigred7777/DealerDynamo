namespace DealerPlatform.Security.Encryption;

/// <summary>
/// Wraps and unwraps data keys with a key-encryption key (KEK) that never leaves the provider. Implementations:
/// <see cref="LocalKeyEncryptionKeyProvider"/> (Development/Test) and <see cref="AzureKeyVaultKeyEncryptionKeyProvider"/>
/// (production); <see cref="KeyEncryptionSetup"/> chooses one from <c>Security:Kek:Provider</c>.
/// <para>
/// Failure contract: <see cref="System.Security.Cryptography.CryptographicException"/> means only "this wrapped key is not
/// authentic here, or its KEK is unknown" and is permanent. A KEK that cannot be reached right now (network, throttling, outage,
/// missing permission) throws <see cref="KeyEncryptionUnavailableException"/>, which callers must not treat as a bad ciphertext.
/// </para>
/// </summary>
public interface IKeyEncryptionKeyProvider
{
    /// <summary>
    /// Wraps <paramref name="dek"/> for <paramref name="context"/>. The result carries the id of the KEK (version) that actually
    /// wrapped it; store that id beside the wrapped key and pass it back to <see cref="Unwrap"/>. It is returned with the wrap,
    /// not read separately, so a KEK rotation between the two can never mislabel a wrapped key.
    /// </summary>
    WrappedDataKey Wrap(byte[] dek, DataKeyContext context);

    /// <summary>
    /// The wrapped key is authenticated against <paramref name="context"/>, so it unwraps only where it was wrapped for. Throws
    /// <see cref="System.Security.Cryptography.CryptographicException"/> when the KEK is unknown or the wrapped key is not authentic,
    /// and <see cref="KeyEncryptionUnavailableException"/> when the KEK cannot be used right now.
    /// </summary>
    byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context);
}

/// <summary>A wrapped data key and the id of the KEK (for Key Vault: the versioned key identifier) that wrapped it.</summary>
public sealed record WrappedDataKey(string KekId, byte[] WrappedKey);

/// <summary>What a wrapped key is bound to: a scope (e.g. "tenant:{id:N}", "dataprotection") and its key id.</summary>
public sealed record DataKeyContext(string Scope, string KeyId)
{
    /// <summary>The scope of the data keys that encrypt the ASP.NET Core Data Protection key ring.</summary>
    public const string DataProtectionScope = "dataprotection";

    public static DataKeyContext ForTenant(Guid tenantId, string keyId) => new($"tenant:{tenantId:N}", keyId);
}

/// <summary>
/// The key-encryption key could not be used right now: the KMS was unreachable, throttled the request, failed, or refused it for
/// lack of permission or because the key version is disabled. Not a <see cref="System.Security.Cryptography.CryptographicException"/>:
/// the wrapped key may be perfectly good, so nothing may be cached or discarded because of it. Retry later; an operator may have to act.
/// </summary>
public sealed class KeyEncryptionUnavailableException : Exception
{
    public KeyEncryptionUnavailableException(string message) : base(message) { }

    public KeyEncryptionUnavailableException(string message, Exception innerException) : base(message, innerException) { }
}
