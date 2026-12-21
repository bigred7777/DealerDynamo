using DealerPlatform.Security.Encryption;

namespace DealerPlatform.Crm.Tests.Infrastructure;

/// <summary>A key-encryption key that can be made unreachable (as in UpQueueKeyOutageTests); shared by the CRM list and look-up tests.</summary>
public sealed class SwitchableKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
{
    public volatile bool Unavailable;

    public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
        Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Wrap(dek, context);

    public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) =>
        Unavailable ? throw new KeyEncryptionUnavailableException("test: unreachable") : inner.Unwrap(kekId, wrapped, context);
}
