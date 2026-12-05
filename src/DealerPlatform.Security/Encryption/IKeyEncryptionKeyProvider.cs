namespace DealerPlatform.Security.Encryption;

/// <summary>Wraps and unwraps data keys with a key-encryption key (KEK) that never leaves the provider. Cloud KMS providers plug in here.</summary>
public interface IKeyEncryptionKeyProvider
{
    /// <summary>Identifies the KEK used by <see cref="Wrap"/>; stored beside each wrapped key so <see cref="Unwrap"/> can pick the right one.</summary>
    string KekId { get; }

    byte[] Wrap(byte[] dek);

    /// <summary>Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the KEK is unknown or the wrapped key is not authentic.</summary>
    byte[] Unwrap(string kekId, byte[] wrapped);
}
