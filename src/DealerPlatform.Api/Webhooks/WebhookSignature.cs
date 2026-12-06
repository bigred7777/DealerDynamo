using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Api.Webhooks;

/// <summary>
/// <c>Crm:Webhooks</c>. <see cref="SigningKey"/> is a secret: environment variable <c>Crm__Webhooks__SigningKey</c> or user secrets,
/// never committed config; at least <see cref="WebhookSignature.MinKeyBytes"/> bytes (UTF-8). Required outside Development/Test
/// (<see cref="Hosting.StartupValidation"/>); without it every signed webhook is refused (401).
/// </summary>
public sealed class WebhookOptions
{
    public const string SectionName = "Crm:Webhooks";
    public const string SigningKeyKey = SectionName + ":SigningKey";

    public string? SigningKey { get; set; }
}

/// <summary>
/// The inbound webhook signature (global constraint): <c>X-DP-Signature</c> = hex HMAC-SHA256 of the raw request body, keyed by the
/// UTF-8 bytes of <c>Crm:Webhooks:SigningKey</c>. Hex is accepted in either case; comparison is constant-time.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-DP-Signature";

    /// <summary>Shortest signing key accepted, in UTF-8 bytes.</summary>
    public const int MinKeyBytes = 32;

    /// <summary>Lower-case hex HMAC-SHA256 of <paramref name="body"/> (what a sender puts in <see cref="HeaderName"/>).</summary>
    public static string Compute(string key, ReadOnlySpan<byte> body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), body));

    /// <summary>
    /// True when <paramref name="header"/> is exactly one 64-character hex value equal to the HMAC of <paramref name="body"/>. False
    /// (never throws) for a missing, malformed or wrong value, and for a key shorter than <see cref="MinKeyBytes"/>.
    /// </summary>
    public static bool Verify(string? key, ReadOnlySpan<byte> body, string? header)
    {
        if (!IsUsableKey(key) || header is null)
            return false;
        var value = header.AsSpan().Trim();
        if (value.Length != HMACSHA256.HashSizeInBytes * 2)
            return false;
        Span<byte> given = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (Convert.FromHexString(value, given, out _, out var written) != System.Buffers.OperationStatus.Done || written != given.Length)
            return false;
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key!), body, expected);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    /// <summary>A key of at least <see cref="MinKeyBytes"/> UTF-8 bytes.</summary>
    public static bool IsUsableKey(string? key) => key is not null && Encoding.UTF8.GetByteCount(key) >= MinKeyBytes;
}
