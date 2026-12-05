using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DealerPlatform.Security.Encryption;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Identity;

/// <summary>
/// Decrypts what <see cref="KekXmlEncryptor"/> wrote. Data Protection creates it by type name from the stored XML, passing the
/// application's service provider, from which the <see cref="IKeyEncryptionKeyProvider"/> is taken.
/// <para>
/// Failures propagate unchanged: <see cref="CryptographicException"/> (unknown KEK, not authentic) and
/// <see cref="KeyEncryptionUnavailableException"/> (Key Vault unreachable). Data Protection never deletes a stored key because of
/// either: it treats the key as unusable for this key-ring load only, and re-reads the repository on the next load. If no ring could
/// be built, nothing is cached and the next call retries; the KEK provider refuses Data Protection wraps for 30 s after an unavailable
/// unwrap so that an outage does not lead Data Protection to create and cache a replacement key.
/// </para>
/// </summary>
public sealed class KekXmlDecryptor : IXmlDecryptor
{
    private readonly IKeyEncryptionKeyProvider _kek;

    public KekXmlDecryptor(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _kek = services.GetRequiredService<IKeyEncryptionKeyProvider>();
    }

    public XElement Decrypt(XElement encryptedElement)
    {
        ArgumentNullException.ThrowIfNull(encryptedElement);
        if (encryptedElement.Name.LocalName != KekXmlEncryptor.ElementName)
            throw new CryptographicException("Not an encrypted Data Protection key element.");
        KekXmlEncryptor.CheckVersion(encryptedElement);

        var keyId = Required(encryptedElement, "keyId");
        var kekId = Required(encryptedElement, "kekId");
        byte[] wrapped, blob;
        try
        {
            wrapped = Convert.FromBase64String(Required(encryptedElement, "wrappedKey"));
            blob = Convert.FromBase64String(Required(encryptedElement, "value"));
        }
        catch (FormatException)
        {
            throw new CryptographicException("The encrypted Data Protection key is malformed.");
        }

        if (blob.Length < KekXmlEncryptor.NonceSize + KekXmlEncryptor.TagSize)
            throw new CryptographicException("The encrypted Data Protection key is malformed.");

        var dek = _kek.Unwrap(kekId, wrapped, new DataKeyContext(KekXmlEncryptor.Scope, keyId));
        var length = blob.Length - KekXmlEncryptor.NonceSize - KekXmlEncryptor.TagSize;
        var plaintext = new byte[length];
        try
        {
            using (var aes = new AesGcm(dek, KekXmlEncryptor.TagSize))
                aes.Decrypt(blob.AsSpan(0, KekXmlEncryptor.NonceSize), blob.AsSpan(KekXmlEncryptor.NonceSize, length),
                    blob.AsSpan(KekXmlEncryptor.NonceSize + length, KekXmlEncryptor.TagSize), plaintext, KekXmlEncryptor.Aad(keyId));
            return XElement.Parse(Encoding.UTF8.GetString(plaintext));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string Required(XElement element, string name) =>
        (string?)element.Element(name) is { Length: > 0 } value
            ? value
            : throw new CryptographicException($"The encrypted Data Protection key has no {name}.");
}
