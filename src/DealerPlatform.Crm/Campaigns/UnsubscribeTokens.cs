using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// <c>Crm:Unsubscribe</c> (Plan 3 Task 16, ruling R6). <see cref="SigningKey"/> and <see cref="PreviousSigningKey"/> are secrets: environment
/// variables (<c>Crm__Unsubscribe__SigningKey</c>) or user secrets, never committed config; each at least <see cref="MinKeyBytes"/> UTF-8
/// bytes. The previous key only verifies (key rotation: links already in inboxes keep working). <see cref="PublicBaseUrl"/> is not a
/// secret: the public origin of the API that serves <c>/u/{token}</c>. Checked at startup by <see cref="Validate"/> in every host that
/// issues or verifies tokens (Api and Workers).
/// </summary>
public sealed class UnsubscribeOptions
{
    public const string SectionName = "Crm:Unsubscribe";
    public const string SigningKeyKey = SectionName + ":" + nameof(SigningKey);
    public const string PreviousSigningKeyKey = SectionName + ":" + nameof(PreviousSigningKey);
    public const string PublicBaseUrlKey = SectionName + ":" + nameof(PublicBaseUrl);

    /// <summary>Shortest key accepted, in UTF-8 bytes.</summary>
    public const int MinKeyBytes = 32;

    public string? SigningKey { get; set; }

    public string? PreviousSigningKey { get; set; }

    public string? PublicBaseUrl { get; set; }

    /// <summary>The settings as configured (unchecked: <see cref="Validate"/> runs at startup).</summary>
    public static UnsubscribeOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return new UnsubscribeOptions
        {
            SigningKey = configuration[SigningKeyKey], PreviousSigningKey = configuration[PreviousSigningKeyKey], PublicBaseUrl = configuration[PublicBaseUrlKey],
        };
    }

    /// <summary>Whether <paramref name="key"/> is set and at least <see cref="MinKeyBytes"/> UTF-8 bytes.</summary>
    public static bool IsUsableKey(string? key) => !string.IsNullOrEmpty(key) && Encoding.UTF8.GetByteCount(key) >= MinKeyBytes;

    /// <summary>
    /// Startup check; messages name the setting, never its value. Everywhere: a key that is set must be at least
    /// <see cref="MinKeyBytes"/> bytes, and a public base URL that is set must be an absolute http(s) URL. Outside Development and Test
    /// (<paramref name="developmentOrTest"/> false): the signing key is required, and the public base URL must be https on a real host.
    /// </summary>
    /// <exception cref="InvalidOperationException">A setting is missing, too short or not a usable URL.</exception>
    public static void Validate(IConfiguration configuration, bool developmentOrTest)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var key = configuration[SigningKeyKey];
        if (!developmentOrTest && string.IsNullOrEmpty(key))
            throw new InvalidOperationException(
                $"Setting '{SigningKeyKey}' is required outside Development (environment variable Crm__Unsubscribe__SigningKey or user secrets).");
        foreach (var (name, value) in new[] { (SigningKeyKey, key), (PreviousSigningKeyKey, configuration[PreviousSigningKeyKey]) })
        {
            if (!string.IsNullOrEmpty(value) && !IsUsableKey(value))
                throw new InvalidOperationException($"Setting '{name}' must be at least {MinKeyBytes} bytes.");
        }

        var url = configuration[PublicBaseUrlKey];
        if (string.IsNullOrWhiteSpace(url))
        {
            if (!developmentOrTest)
                throw new InvalidOperationException($"Setting '{PublicBaseUrlKey}' is required outside Development: the public https origin of the API.");
            return;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp)
            || !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment))
            throw new InvalidOperationException($"Setting '{PublicBaseUrlKey}' must be an absolute http(s) URL without a query.");
        if (!developmentOrTest && (parsed.Scheme != Uri.UriSchemeHttps || IsLoopback(parsed)))
            throw new InvalidOperationException(
                $"Setting '{PublicBaseUrlKey}' must be the API's public https URL outside Development (the default points at localhost).");
    }

    private static bool IsLoopback(Uri url) =>
        url.IsLoopback || string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(url.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
}

/// <summary>
/// Unsubscribe link tokens (ruling R6, replacing the brief's Data Protection key): <c>v1.</c> + base64url(tenantId (16 bytes) ‖
/// customerEmailId (16 bytes) ‖ HMAC-SHA256 (32 bytes)), the MAC keyed by the UTF-8 bytes of <c>Crm:Unsubscribe:SigningKey</c> over a
/// version label and the 32 id bytes. Verification accepts the current key or <c>PreviousSigningKey</c>, compares in constant time and
/// never throws. Tokens are bearer secrets: never logged. Singleton.
/// </summary>
public sealed class UnsubscribeTokens(UnsubscribeOptions options)
{
    public const string Prefix = "v1.";
    private const int IdBytes = 32;
    private const int MacBytes = HMACSHA256.HashSizeInBytes;
    private const int PayloadBytes = IdBytes + MacBytes;
    private static readonly byte[] Label = "dp:crm.unsubscribe:v1"u8.ToArray();

    private readonly UnsubscribeOptions _options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>Length of every v1 token: the prefix and 64 bytes in unpadded base64url.</summary>
    public const int TokenLength = 3 + 86;

    /// <summary>Whether tokens can be issued (a usable signing key is configured).</summary>
    public bool CanIssue => UnsubscribeOptions.IsUsableKey(_options.SigningKey);

    /// <summary>Whether links can be issued: a usable signing key and a public base URL.</summary>
    public bool CanIssueLinks => CanIssue && BaseUrl is not null;

    /// <summary>The length of every link <see cref="LinkFor"/> makes (0 when links cannot be issued).</summary>
    public int LinkLength => BaseUrl is { } baseUrl ? baseUrl.Length + "/u/".Length + TokenLength : 0;

    private string? BaseUrl => _options.PublicBaseUrl?.Trim().TrimEnd('/') is { Length: > 0 } url ? url : null;

    /// <summary>The token for (<paramref name="tenantId"/>, <paramref name="customerEmailId"/>), signed with the current key.</summary>
    /// <exception cref="InvalidOperationException">No usable signing key is configured.</exception>
    public string Issue(Guid tenantId, Guid customerEmailId)
    {
        if (!CanIssue)
            throw new InvalidOperationException($"Setting '{UnsubscribeOptions.SigningKeyKey}' is not configured (or too short); unsubscribe links cannot be issued.");
        Span<byte> payload = stackalloc byte[PayloadBytes];
        WriteIds(payload, tenantId, customerEmailId);
        Mac(_options.SigningKey!, payload[..IdBytes], payload[IdBytes..]);
        return Prefix + Base64Url.EncodeToString(payload);
    }

    /// <summary>The public link: <c>{PublicBaseUrl}/u/{token}</c>.</summary>
    /// <exception cref="InvalidOperationException">No usable signing key or no public base URL is configured.</exception>
    public string LinkFor(Guid tenantId, Guid customerEmailId)
    {
        var baseUrl = BaseUrl;
        if (baseUrl is null)
            throw new InvalidOperationException($"Setting '{UnsubscribeOptions.PublicBaseUrlKey}' is not configured; unsubscribe links cannot be issued.");
        return baseUrl + "/u/" + Issue(tenantId, customerEmailId);
    }

    /// <summary>True, with the ids, when <paramref name="token"/> is a well-formed v1 token whose MAC matches the current or previous key.</summary>
    public bool TryVerify(string? token, out Guid tenantId, out Guid customerEmailId)
    {
        tenantId = Guid.Empty;
        customerEmailId = Guid.Empty;
        if (token is null || !token.StartsWith(Prefix, StringComparison.Ordinal) || token.Length > 200)
            return false;
        Span<byte> payload = stackalloc byte[PayloadBytes];
        var encoded = token.AsSpan(Prefix.Length);
        if (!Base64Url.IsValid(encoded, out var decodedLength) || decodedLength != PayloadBytes)
            return false;
        if (!Base64Url.TryDecodeFromChars(encoded, payload, out var written) || written != PayloadBytes)
            return false;

        Span<byte> expected = stackalloc byte[MacBytes];
        var ok = false;
        foreach (var key in new[] { _options.SigningKey, _options.PreviousSigningKey })
        {
            if (!UnsubscribeOptions.IsUsableKey(key))
                continue;
            Mac(key!, payload[..IdBytes], expected);
            // Both keys are always tried when configured, so timing does not reveal which one matched.
            ok |= CryptographicOperations.FixedTimeEquals(expected, payload[IdBytes..]);
        }

        if (!ok)
            return false;
        tenantId = new Guid(payload[..16]);
        customerEmailId = new Guid(payload[16..IdBytes]);
        return true;
    }

    private static void WriteIds(Span<byte> destination, Guid tenantId, Guid customerEmailId)
    {
        if (!tenantId.TryWriteBytes(destination[..16]) || !customerEmailId.TryWriteBytes(destination[16..IdBytes]))
            throw new InvalidOperationException("Could not write the token ids.");
    }

    private static void Mac(string key, ReadOnlySpan<byte> ids, Span<byte> destination)
    {
        Span<byte> message = stackalloc byte[Label.Length + IdBytes];
        Label.CopyTo(message);
        ids.CopyTo(message[Label.Length..]);
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), message, destination);
    }
}
