namespace DealerPlatform.Security.Encryption;

/// <summary>Wraps and unwraps data keys with a key-encryption key (KEK) that never leaves the provider. Cloud KMS providers plug in here.</summary>
public interface IKeyEncryptionKeyProvider
{
    /// <summary>Identifies the KEK used by <see cref="Wrap"/>; stored beside each wrapped key so <see cref="Unwrap"/> can pick the right one.</summary>
    string KekId { get; }

    /// <summary>The wrapped key is authenticated against <paramref name="context"/>, so it unwraps only where it was wrapped for.</summary>
    byte[] Wrap(byte[] dek, DataKeyContext context);

    /// <summary>Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the KEK is unknown or the wrapped key is not authentic.</summary>
    byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context);
}

/// <summary>What a wrapped key is bound to: a scope (e.g. "tenant:{id:N}", "dataprotection") and its key id.</summary>
public sealed record DataKeyContext(string Scope, string KeyId)
{
    public static DataKeyContext ForTenant(Guid tenantId, string keyId) => new($"tenant:{tenantId:N}", keyId);
}
