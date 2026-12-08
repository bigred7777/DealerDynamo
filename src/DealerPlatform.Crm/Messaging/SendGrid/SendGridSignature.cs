using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// SendGrid's signed event webhook (spec 7.4): <c>X-Twilio-Email-Event-Webhook-Signature</c> is Base64(DER ECDSA P-256 / SHA-256) over the
/// UTF-8 bytes of <c>X-Twilio-Email-Event-Webhook-Timestamp</c> followed by the exact raw request body; the key is the subuser's public key
/// (Base64 DER SubjectPublicKeyInfo). A timestamp more than <see cref="ReplayWindow"/> from now (either way) is refused, so a captured request
/// cannot be replayed later. Pure; never throws for bad input (false).
/// </summary>
public static class SendGridSignature
{
    public const string SignatureHeader = "X-Twilio-Email-Event-Webhook-Signature";
    public const string TimestampHeader = "X-Twilio-Email-Event-Webhook-Timestamp";

    /// <summary>The replay window (global constraint: 5 minutes).</summary>
    public static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(5);

    /// <summary>The longest timestamp header accepted (Unix seconds).</summary>
    private const int MaxTimestampLength = 12;

    /// <summary>A DER P-256 signature is at most 72 bytes; anything much longer is not one.</summary>
    private const int MaxSignatureBytes = 80;

    /// <summary>The OID of NIST P-256 (secp256r1, prime256v1), the only curve SendGrid signs with.</summary>
    public const string P256Oid = "1.2.840.10045.3.1.7";

    private static readonly HashSet<string> P256Names = new(StringComparer.OrdinalIgnoreCase) { "nistP256", "ECDSA_P256", "secp256r1", "prime256v1" };

    /// <summary>A named curve whose OID is <see cref="P256Oid"/> (some platforms report only the friendly name of a named curve).</summary>
    internal static bool IsP256(ECCurve curve) =>
        curve.IsNamed && (curve.Oid.Value is { } value ? value == P256Oid : curve.Oid.FriendlyName is { } name && P256Names.Contains(name));

    /// <summary>
    /// Whether <paramref name="signatureBase64"/> is <paramref name="publicKeyBase64"/>'s signature of <paramref name="timestamp"/> +
    /// <paramref name="rawBody"/>, and the timestamp (Unix seconds) is within <see cref="ReplayWindow"/> of <paramref name="now"/>.
    /// </summary>
    public static bool IsValid(string publicKeyBase64, string timestamp, byte[] rawBody, string signatureBase64, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(publicKeyBase64) || string.IsNullOrEmpty(timestamp) || rawBody is null || string.IsNullOrWhiteSpace(signatureBase64))
            return false;
        if (timestamp.Length > MaxTimestampLength || !timestamp.All(char.IsAsciiDigit)
            || !long.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        DateTimeOffset signedAt;
        try
        {
            signedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }

        if ((now - signedAt).Duration() > ReplayWindow)
            return false;

        Span<byte> signature = stackalloc byte[MaxSignatureBytes];
        if (!Convert.TryFromBase64String(signatureBase64.Trim(), signature, out var signatureLength) || signatureLength == 0)
            return false;

        byte[] key;
        try
        {
            key = Convert.FromBase64String(publicKeyBase64.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        var prefix = Encoding.UTF8.GetBytes(timestamp);
        var data = new byte[prefix.Length + rawBody.Length];
        prefix.CopyTo(data, 0);
        rawBody.CopyTo(data, prefix.Length);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(key, out _);
            // Fix round 1 (M4): P-256 exactly (OID 1.2.840.10045.3.1.7), not merely a 256-bit key (brainpoolP256r1, secp256k1).
            if (!IsP256(ecdsa.ExportParameters(false).Curve))
                return false;
            return ecdsa.VerifyData(data, signature[..signatureLength], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
