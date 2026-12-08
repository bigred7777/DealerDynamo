using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>
/// Twilio's request signature (<c>X-Twilio-Signature</c>, spec 7.4): Base64(HMAC-SHA1(auth token, full URL + every POST parameter's name and
/// value, concatenated in ordinal order of the names)). The URL is the exact public URL Twilio was given (scheme, host, path and query), built
/// from <c>Webhooks:PublicBaseUrl</c>, never from forwarded headers. Compared in constant time.
/// </summary>
public static class TwilioSignature
{
    public const string HeaderName = "X-Twilio-Signature";

    /// <summary>The expected signature for the request (Base64).</summary>
    public static string Compute(string authToken, string fullUrl, IReadOnlyDictionary<string, string> form)
    {
        ArgumentException.ThrowIfNullOrEmpty(authToken);
        ArgumentNullException.ThrowIfNull(fullUrl);
        ArgumentNullException.ThrowIfNull(form);
        return Convert.ToBase64String(Mac(authToken, fullUrl, form));
    }

    /// <summary>Whether <paramref name="headerSignature"/> is the signature of the request under <paramref name="authToken"/>.</summary>
    public static bool IsValid(string authToken, string fullUrl, IReadOnlyDictionary<string, string> form, string headerSignature)
    {
        if (string.IsNullOrEmpty(authToken) || string.IsNullOrEmpty(headerSignature) || fullUrl is null || form is null)
            return false;
        Span<byte> given = stackalloc byte[HMACSHA1.HashSizeInBytes];
        if (!Convert.TryFromBase64String(headerSignature.Trim(), given, out var written) || written != HMACSHA1.HashSizeInBytes)
            return false;
        return CryptographicOperations.FixedTimeEquals(Mac(authToken, fullUrl, form), given);
    }

    private static byte[] Mac(string authToken, string fullUrl, IReadOnlyDictionary<string, string> form)
    {
        var data = new StringBuilder(fullUrl);
        foreach (var (name, value) in form.OrderBy(p => p.Key, StringComparer.Ordinal))
            data.Append(name).Append(value);
        // Twilio's signature scheme is HMAC-SHA1; this verifies it, it does not choose it.
#pragma warning disable CA5350
        return HMACSHA1.HashData(Encoding.UTF8.GetBytes(authToken), Encoding.UTF8.GetBytes(data.ToString()));
#pragma warning restore CA5350
    }
}
