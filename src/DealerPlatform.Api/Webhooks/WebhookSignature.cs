using System.Security.Cryptography;
using System.Text;

namespace DealerPlatform.Api.Webhooks;

/// <summary>
/// <c>Crm:Webhooks</c>. <see cref="SigningKey"/> is a secret: environment variable <c>Crm__Webhooks__SigningKey</c> or user secrets,
/// never committed config; at least <see cref="WebhookSignature.MinKeyBytes"/> bytes (UTF-8). Required outside Development/Test
/// (<see cref="Hosting.StartupValidation"/>); without it every signed webhook is refused (401). <see cref="PreviousSigningKey"/>
/// (final review M1, same rules, optional) only verifies: during a rotation the relay may still sign with the old key.
/// </summary>
public sealed class WebhookOptions
{
    public const string SectionName = "Crm:Webhooks";
    public const string SigningKeyKey = SectionName + ":SigningKey";
    public const string PreviousSigningKeyKey = SectionName + ":PreviousSigningKey";

    public string? SigningKey { get; set; }

    public string? PreviousSigningKey { get; set; }
}

/// <summary>
/// The inbound webhook signature (global constraint): <c>X-DP-Signature</c> = hex HMAC-SHA256 keyed by the UTF-8 bytes of
/// <c>Crm:Webhooks:SigningKey</c>, over the raw request body, or, for a route that is told its routing key in a header (the email
/// webhook's <c>X-DP-Recipient</c>, R28), over <c>UTF-8(prefix) + "\n" + body</c>, so the routing header cannot be swapped without
/// the key. Hex is accepted in either case; comparison is constant-time.
/// </summary>
public static class WebhookSignature
{
    public const string HeaderName = "X-DP-Signature";

    /// <summary>Shortest signing key accepted, in UTF-8 bytes.</summary>
    public const int MinKeyBytes = 32;

    /// <summary>Hex characters in a signature.</summary>
    public const int HexLength = HMACSHA256.HashSizeInBytes * 2;

    /// <summary>Lower-case hex HMAC-SHA256 of <paramref name="body"/>.</summary>
    public static string Compute(string key, ReadOnlySpan<byte> body) => Compute(key, null, body);

    /// <summary>
    /// Lower-case hex HMAC-SHA256 of <c>UTF-8(prefix) + "\n" + body</c> when <paramref name="prefix"/> is given, else of the body
    /// alone (what a sender puts in <see cref="HeaderName"/>).
    /// </summary>
    public static string Compute(string key, string? prefix, ReadOnlySpan<byte> body)
    {
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Mac(key, prefix, body, mac);
        return Convert.ToHexStringLower(mac);
    }

    /// <summary>One value of exactly <see cref="HexLength"/> hex characters (checked before any body is read).</summary>
    public static bool IsWellFormed(string? header)
    {
        if (header is null)
            return false;
        var value = header.AsSpan().Trim();
        if (value.Length != HexLength)
            return false;
        foreach (var c in value)
        {
            if (!char.IsAsciiHexDigit(c))
                return false;
        }
        return true;
    }

    /// <summary>Body-only form of <see cref="Verify(string?, string?, ReadOnlySpan{byte}, string?)"/>.</summary>
    public static bool Verify(string? key, ReadOnlySpan<byte> body, string? header) => Verify(key, null, body, header);

    /// <summary>
    /// True when <paramref name="header"/> is well-formed and equals the HMAC of <paramref name="prefix"/> (if any) and
    /// <paramref name="body"/>. False (never throws) for a missing, malformed or wrong value, and for a key shorter than
    /// <see cref="MinKeyBytes"/>.
    /// </summary>
    public static bool Verify(string? key, string? prefix, ReadOnlySpan<byte> body, string? header)
    {
        if (!IsUsableKey(key) || !IsWellFormed(header))
            return false;
        Span<byte> given = stackalloc byte[HMACSHA256.HashSizeInBytes];
        if (Convert.FromHexString(header!.AsSpan().Trim(), given, out _, out var written) != System.Buffers.OperationStatus.Done || written != given.Length)
            return false;
        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        Mac(key!, prefix, body, expected);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    /// <summary>
    /// <see cref="Verify(string?, string?, ReadOnlySpan{byte}, string?)"/> against <see cref="WebhookOptions.SigningKey"/> or
    /// <see cref="WebhookOptions.PreviousSigningKey"/> (key rotation, mirroring the unsubscribe tokens). Both are always computed, each
    /// compared in constant time, so the time taken does not tell which key matched.
    /// </summary>
    public static bool Verify(WebhookOptions options, string? prefix, ReadOnlySpan<byte> body, string? header)
    {
        ArgumentNullException.ThrowIfNull(options);
        var current = Verify(options.SigningKey, prefix, body, header);
        var previous = !string.IsNullOrEmpty(options.PreviousSigningKey) && Verify(options.PreviousSigningKey, prefix, body, header);
        return current | previous;
    }

    /// <summary>A key of at least <see cref="MinKeyBytes"/> UTF-8 bytes.</summary>
    public static bool IsUsableKey(string? key) => key is not null && Encoding.UTF8.GetByteCount(key) >= MinKeyBytes;

    private static void Mac(string key, string? prefix, ReadOnlySpan<byte> body, Span<byte> destination)
    {
        // Incremental, so the (up to 10 MiB) body is never copied to prepend the prefix.
        using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key));
        if (prefix is not null)
        {
            hmac.AppendData(Encoding.UTF8.GetBytes(prefix));
            hmac.AppendData("\n"u8);
        }
        hmac.AppendData(body);
        hmac.GetHashAndReset(destination);
    }
}
