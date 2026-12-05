using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using DealerPlatform.Security.Encryption;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;

namespace DealerPlatform.Identity;

/// <summary>
/// Encrypts Data Protection key XML before it is written to <c>identity.DataProtectionKey</c>: a fresh random 32-byte key per
/// element encrypts it with AES-256-GCM, and that key is wrapped by the <see cref="IKeyEncryptionKeyProvider"/> under
/// <c>DataKeyContext("dataprotection", keyId)</c>. The stored element holds only the key id, the KEK id, the wrapped key and the
/// ciphertext; <see cref="KekXmlDecryptor"/> reverses it.
/// </summary>
public sealed class KekXmlEncryptor(IKeyEncryptionKeyProvider kek) : IXmlEncryptor
{
    public const string Scope = DataKeyContext.DataProtectionScope;
    internal const string ElementName = "encryptedKey";
    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    private const string Version = "1";

    public EncryptedXmlInfo Encrypt(XElement plaintextElement)
    {
        ArgumentNullException.ThrowIfNull(plaintextElement);
        var keyId = Guid.NewGuid().ToString("N");
        var dek = RandomNumberGenerator.GetBytes(32);
        var plaintext = Encoding.UTF8.GetBytes(plaintextElement.ToString(SaveOptions.DisableFormatting));
        try
        {
            var blob = new byte[NonceSize + plaintext.Length + TagSize];
            var nonce = blob.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using (var aes = new AesGcm(dek, TagSize))
                aes.Encrypt(nonce, plaintext, blob.AsSpan(NonceSize, plaintext.Length), blob.AsSpan(NonceSize + plaintext.Length, TagSize), Aad(keyId));
            var wrapped = kek.Wrap(dek, new DataKeyContext(Scope, keyId));

            var element = new XElement(ElementName,
                new XComment(" Encrypted with a data key wrapped by DealerPlatform's key-encryption key. "),
                new XAttribute("version", Version),
                new XElement("keyId", keyId),
                new XElement("kekId", wrapped.KekId), // the KEK version that wrapped it, returned with the wrap
                new XElement("wrappedKey", Convert.ToBase64String(wrapped.WrappedKey)),
                new XElement("value", Convert.ToBase64String(blob)));
            return new EncryptedXmlInfo(element, typeof(KekXmlDecryptor));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dek);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <summary>Binds the ciphertext to its data key id, so a value cannot be paired with another element's key.</summary>
    internal static byte[] Aad(string keyId) => Encoding.UTF8.GetBytes($"dataprotection-xml|{Version}|{keyId}");

    internal static string CheckVersion(XElement element) =>
        (string?)element.Attribute("version") == Version
            ? Version
            : throw new CryptographicException("Unsupported encrypted Data Protection key format.");
}
