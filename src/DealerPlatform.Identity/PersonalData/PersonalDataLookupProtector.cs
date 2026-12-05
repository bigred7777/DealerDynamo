using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;

namespace DealerPlatform.Identity.PersonalData;

/// <summary>
/// Identity's <see cref="ILookupProtector"/>: protects UserName, Email, PhoneNumber, the normalized lookups and token values
/// (authenticator keys, recovery codes). Lookups must be deterministic (Identity searches by the protected NormalizedEmail), so
/// this is a synthetic-IV construction: nonce = HMAC-SHA256(macKey, plaintext)[..12], then AES-256-GCM with that nonce. Equal
/// plaintexts give equal ciphertexts (the property lookups need); different plaintexts never share a nonce except by a 96-bit
/// HMAC collision. Unprotect authenticates the ciphertext and re-derives the nonce. Both keys are derived with HKDF from the
/// key-ring entry. Output: base64url(nonce | ciphertext | tag).
/// </summary>
public sealed class PersonalDataLookupProtector(PersonalDataKeyRing keyRing) : ILookupProtector
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly ConcurrentDictionary<string, (byte[] Enc, byte[] Mac)> _derived = new(StringComparer.Ordinal);

    public string? Protect(string keyId, string? data)
    {
        if (data is null)
            return null;
        var (enc, mac) = Keys(keyId);
        var plaintext = Encoding.UTF8.GetBytes(data);
        var blob = new byte[NonceSize + plaintext.Length + TagSize];
        HMACSHA256.HashData(mac, plaintext).AsSpan(0, NonceSize).CopyTo(blob);
        using (var aes = new AesGcm(enc, TagSize))
            aes.Encrypt(blob.AsSpan(0, NonceSize), plaintext, blob.AsSpan(NonceSize, plaintext.Length),
                blob.AsSpan(NonceSize + plaintext.Length, TagSize), Aad(keyId));
        return Base64Url.EncodeToString(blob);
    }

    public string? Unprotect(string keyId, string? data)
    {
        if (data is null)
            return null;
        var (enc, mac) = Keys(keyId);
        byte[] blob;
        try { blob = Base64Url.DecodeFromChars(data); }
        catch (FormatException) { throw new CryptographicException("Malformed protected personal data."); }
        if (blob.Length < NonceSize + TagSize)
            throw new CryptographicException("Malformed protected personal data.");

        var length = blob.Length - NonceSize - TagSize;
        var plaintext = new byte[length];
        using (var aes = new AesGcm(enc, TagSize))
            aes.Decrypt(blob.AsSpan(0, NonceSize), blob.AsSpan(NonceSize, length), blob.AsSpan(NonceSize + length, TagSize), plaintext, Aad(keyId));
        if (!CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(mac, plaintext).AsSpan(0, NonceSize), blob.AsSpan(0, NonceSize)))
            throw new CryptographicException("Protected personal data failed verification.");
        return Encoding.UTF8.GetString(plaintext);
    }

    private (byte[] Enc, byte[] Mac) Keys(string keyId) => _derived.GetOrAdd(keyId, id =>
    {
        var master = keyRing.GetKey(id);
        return (HKDF.Expand(HashAlgorithmName.SHA256, master, 32, Encoding.UTF8.GetBytes("dealerplatform-identity-lookup-enc")),
                HKDF.Expand(HashAlgorithmName.SHA256, master, 32, Encoding.UTF8.GetBytes("dealerplatform-identity-lookup-mac")));
    });

    private static byte[] Aad(string keyId) => Encoding.UTF8.GetBytes($"identity-lookup|{keyId}");
}
