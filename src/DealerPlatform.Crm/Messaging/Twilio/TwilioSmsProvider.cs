using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>
/// The Twilio SMS adapter (Plan 4 Task 9, spec 7.1/7.2), registered keyed under <see cref="Data.Integration.ProviderKind.Twilio"/>. A
/// singleton: HTTP through <see cref="TwilioClient"/> (named clients), the connection's credentials through <see cref="ConnectionSecretReader"/>
/// (current version) and its webhook route key through <see cref="ProviderWebhookRouteService"/>. Logs message ids and reason codes only:
/// never a number, a body, a credential or a response body.
/// <para>
/// <b>Send</b>: <c>POST /2010-04-01/Accounts/{account}/Messages.json</c> (the subaccount, or a dealer-owned connection's own account:
/// <see cref="TwilioConnectionConfig"/>) with <c>MessagingServiceSid</c>, <c>From</c> (the rooftop's
/// number, fix round 1), <c>To</c>, <c>Body</c>,
/// <c>StatusCallback</c> = <c>{Webhooks:PublicBaseUrl}/webhooks/twilio/{routeKey}/status?m={messageId:N}</c> and <c>ValidityPeriod</c> (the
/// claim's seconds, capped at Twilio's <see cref="MaxValidityPeriodSeconds"/>). Returns the <c>sid</c> and <c>num_segments</c>.
/// </para>
/// <para>
/// <b>Classification</b> (the provider contract of <see cref="ISmsProvider"/>, rulings R3/R4):
/// <list type="bullet">
/// <item>Transient only when Twilio provably did not accept it: HTTP 429 or 5xx; a name resolution or connection failure before anything was
/// sent; or a problem found before the request (config, secret, route key, platform setting).</item>
/// <item>Unknown for anything after the request may have been written: a timeout, an I/O error or reset while sending or reading, a 2xx whose
/// body is not the JSON expected (no <c>sid</c>), or any other unexpected status.</item>
/// <item>4xx: Twilio's error <c>code</c> decides: <see cref="OptedOutCode"/> → OptedOut; <c>21211</c>, <c>21612</c>, <c>21614</c> and any other
/// code → Permanent. The failure code is Twilio's bare number (the third-party consent kill switch compares it with its complaint codes), or
/// <c>twilio-http-{status}</c> when the body has none.</item>
/// </list>
/// </para>
/// <para>
/// <b>Lookup</b> (the reaper): <c>GET Messages.json?To=</c>, every page (at most <see cref="MaxLookupPages"/>), then filtered here:
/// outbound, created inside the window, from any number. No server-side <c>From</c> or <c>DateSent</c> filter: a message Twilio still queues
/// has no <c>date_sent</c> and may have no <c>from</c> yet, and a pooled Messaging Service may have sent it from another number; hiding it
/// would turn a sent message into NotFound and a resend. Exactly one with the claim's body hash and from the claim's number (or no number
/// yet) → Found; several → Unknown; any other outbound message to the number in the window (another sender, or a re-encoded body) →
/// Unknown; nothing at all, every page read → NotFound. Any error → Unknown. GETs are retried once on 429, 5xx, a connection failure or a timeout.
/// </para>
/// </summary>
public sealed partial class TwilioSmsProvider(
    TwilioClient client, ConnectionSecretReader secrets, ProviderWebhookRouteService routes, IConfiguration configuration,
    ILogger<TwilioSmsProvider> logger) : ISmsProvider
{
    /// <summary>The platform setting with the API's public origin (callback URLs; spec 7.4).</summary>
    public const string PublicBaseUrlKey = MessagingProviders.WebhooksPublicBaseUrlKey;

    /// <summary>Twilio's error code for "the recipient has opted out" (carrier or Twilio STOP).</summary>
    public const string OptedOutCode = "21610";

    /// <summary>Twilio's largest accepted <c>ValidityPeriod</c>, in seconds.</summary>
    public const int MaxValidityPeriodSeconds = 36000;

    /// <summary>The most list pages a lookup reads before giving up as Unknown.</summary>
    public const int MaxLookupPages = 10;

    /// <summary>Error codes that name a recipient that can never receive this text (still Permanent, like every other 4xx).</summary>
    public static readonly IReadOnlySet<string> InvalidRecipientCodes = new HashSet<string>(StringComparer.Ordinal) { "21211", "21612", "21614" };

    private const int MaxResponseBytes = 1024 * 1024;

    /// <summary>
    /// Final fix wave (F2): Twilio's connection overrides, appended as the URL fragment of every webhook URL we give it: retry up to 5 times
    /// (<c>rc</c>) on a 5xx, a connect timeout or a read timeout (<c>rp</c>); by default Twilio does not retry a 5xx. Twilio leaves the fragment out
    /// of the request it sends (and so of the signed URL), so signature verification is unchanged. TO VERIFY with Twilio (spec 12): that
    /// Messaging Service webhook URLs honour <c>#rc</c>/<c>#rp</c> as the per-message callback does.
    /// </summary>
    public const string ConnectionOverrides = "#rc=5&rp=5xx,ct,rt";

    /// <summary>A URL without its fragment (the connection overrides), for comparing a URL we set with the one Twilio reports back.</summary>
    public static string WithoutFragment(string? url) => url is null ? "" : url.Split('#', 2)[0];

    /// <summary>The status callback path of a route key (the inbound path is <see cref="InboundPath"/>).</summary>
    public static string StatusPath(string routeKey) => $"/webhooks/twilio/{routeKey}/status";

    public static string InboundPath(string routeKey) => $"/webhooks/twilio/{routeKey}/sms";

    /// <summary><c>{publicBaseUrl}/webhooks/twilio/{routeKey}/status?m={messageId:N}</c> plus <see cref="ConnectionOverrides"/> (F2).</summary>
    public static string StatusCallbackUrl(string publicBaseUrl, string routeKey, Guid messageId) =>
        (MessagingProviders.NormalizePublicBaseUrl(publicBaseUrl) ?? throw new ArgumentException("A public base URL is required.", nameof(publicBaseUrl)))
        + StatusPath(routeKey) + "?m=" + messageId.ToString("N") + ConnectionOverrides;

    public async Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(sms);
        var (config, credentials) = await PrepareAsync(connection, sms.MessageId, ct);
        var baseUrl = MessagingProviders.NormalizePublicBaseUrl(configuration[PublicBaseUrlKey]);
        if (baseUrl is null)
            throw Refused(ProviderFailureKind.Transient, "twilio-no-public-base-url", sms.MessageId);
        string? routeKey;
        try
        {
            routeKey = await routes.GetActiveKeyAsync(connection.TenantId, connection.ConnectionId, ct);
        }
        catch (Exception e) when (!(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // T2: a cancellation here (a timeout: the send has no cancellable token) is before anything was sent: Transient. N1: the caller's
            // own cancellation propagates.
            LogPrepareFailed(logger, sms.MessageId, "twilio-route-key-unreadable", e.GetType().Name);
            throw new ProviderSendException(ProviderFailureKind.Transient, "twilio-route-key-unreadable");
        }

        if (routeKey is null)
            throw Refused(ProviderFailureKind.Transient, "twilio-no-route-key", sms.MessageId);

        var form = new List<KeyValuePair<string, string>>
        {
            new("MessagingServiceSid", config.MessagingServiceSid),
            // Fix round 1 (I1, R5): the rooftop's own number, so the text goes out on it and replies route back to the rooftop (a
            // tenant-level Messaging Service pools several rooftops' numbers). TO VERIFY with Twilio (spec 12): that From takes precedence
            // over the service's sender pool when both are given while the service's other settings (ValidityPeriod, callbacks) still apply.
            new("From", sms.From),
            new("To", sms.To),
            new("Body", sms.Body),
            new("StatusCallback", StatusCallbackUrl(baseUrl, routeKey, sms.MessageId)),
        };
        if (sms.ValidityPeriodSeconds is { } validity)
            form.Add(new("ValidityPeriod", Math.Clamp(validity, 1, MaxValidityPeriodSeconds).ToString(CultureInfo.InvariantCulture)));

        HttpResponseMessage response;
        try
        {
            response = await client.PostMessageAsync(config, credentials, form, ct);
        }
        catch (HttpRequestException e) when (NotSent(e))
        {
            // Name resolution, connecting, TLS or proxy: nothing reached Twilio.
            throw Refused(ProviderFailureKind.Transient, "twilio-connect-failed", sms.MessageId, e);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            // The request may have reached Twilio (a timeout, a reset while writing or reading): unknown, never resent automatically.
            throw Refused(ProviderFailureKind.Unknown, "twilio-no-response", sms.MessageId, e);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            byte[] body;
            try
            {
                body = await ReadBoundedAsync(response, ct);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TimeoutException or InvalidDataException)
            {
                if (status is 429 or >= 500 and < 600)
                    throw Refused(ProviderFailureKind.Transient, "twilio-http-" + status.ToString(CultureInfo.InvariantCulture), sms.MessageId);
                if (status is >= 400 and < 500)
                    throw Refused(ProviderFailureKind.Permanent, "twilio-http-" + status.ToString(CultureInfo.InvariantCulture), sms.MessageId);
                throw Refused(ProviderFailureKind.Unknown, "twilio-unreadable-response", sms.MessageId, e);
            }

            if (response.IsSuccessStatusCode)
                return Accepted(body, sms.MessageId);
            if (status is 429 or >= 500 and < 600)
                throw Refused(ProviderFailureKind.Transient, "twilio-http-" + status.ToString(CultureInfo.InvariantCulture), sms.MessageId);
            if (status is >= 400 and < 500)
            {
                var code = ErrorCode(body);
                if (code == OptedOutCode)
                    throw Refused(ProviderFailureKind.OptedOut, code, sms.MessageId);
                throw Refused(ProviderFailureKind.Permanent, code ?? "twilio-http-" + status.ToString(CultureInfo.InvariantCulture), sms.MessageId);
            }

            throw Refused(ProviderFailureKind.Unknown, "twilio-http-" + status.ToString(CultureInfo.InvariantCulture), sms.MessageId);
        }
    }

    public async Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(lookup);
        TwilioConnectionConfig config;
        ProviderCredentials credentials;
        try
        {
            (config, credentials) = await PrepareAsync(connection, lookup.MessageId, ct);
        }
        catch (ProviderSendException)
        {
            return new SendLookupResult.Unknown();
        }

        var matches = new List<string>();
        var others = 0;
        string? next = TwilioClient.MessagesPath(config) + "?To=" + Uri.EscapeDataString(lookup.To) + "&PageSize=100";
        for (var page = 0; next is not null; page++)
        {
            if (page == MaxLookupPages)
            {
                LogLookup(logger, lookup.MessageId, "twilio-lookup-too-many-pages");
                return new SendLookupResult.Unknown();
            }

            if (await GetPageAsync(config, credentials, next, lookup.MessageId, ct) is not { } document)
                return new SendLookupResult.Unknown();
            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var messages) || messages.ValueKind != JsonValueKind.Array)
                {
                    LogLookup(logger, lookup.MessageId, "twilio-lookup-bad-response");
                    return new SendLookupResult.Unknown();
                }

                foreach (var m in messages.EnumerateArray())
                {
                    if (!IsCandidate(m, lookup))
                        continue;
                    // Fix round 1 (I1): Found only for our body from our number (or from no number yet, while queued); every other
                    // outbound text to the recipient in the window, whatever number it came from, makes the answer Unknown, never NotFound.
                    var body = Text(m, "body") ?? "";
                    var from = Text(m, "from");
                    if (SHA256.HashData(Encoding.UTF8.GetBytes(body)).AsSpan().SequenceEqual(lookup.BodyHash) && Text(m, "sid") is { Length: > 0 } sid
                        && (string.IsNullOrEmpty(from) || string.Equals(from, lookup.From, StringComparison.Ordinal)))
                        matches.Add(sid);
                    else
                        others++;
                }

                next = root.TryGetProperty("next_page_uri", out var uri) && uri.ValueKind == JsonValueKind.String && uri.GetString() is { Length: > 0 } u
                    ? u
                    : null;
            }
        }

        if (matches.Distinct(StringComparer.Ordinal).ToList() is [var only])
            return new SendLookupResult.Found(only);
        if (matches.Count > 0 || others > 0)
        {
            LogLookup(logger, lookup.MessageId, matches.Count > 0 ? "twilio-lookup-ambiguous" : "twilio-lookup-other-messages");
            return new SendLookupResult.Unknown();
        }

        return new SendLookupResult.NotFound();
    }

    /// <summary>An outbound message (from any number: Twilio may pick a pooled sender) created inside the lookup window (or undated).</summary>
    private static bool IsCandidate(JsonElement m, SendLookup lookup)
    {
        if (m.ValueKind != JsonValueKind.Object)
            return false;
        if (Text(m, "direction") is not { } direction || !direction.StartsWith("outbound", StringComparison.OrdinalIgnoreCase))
            return false;
        // An unparseable date cannot rule the message out: it stays a candidate (never NotFound by mistake).
        return ParseDate(Text(m, "date_created")) is not { } created
               || (created >= lookup.SentAfterUtc && created <= lookup.SentBeforeUtc);
    }

    /// <summary>Twilio's RFC 2822 dates, e.g. <c>Mon, 16 Aug 2010 03:45:01 +0000</c> (UTC).</summary>
    internal static DateTime? ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return DateTimeOffset.TryParseExact(value.Trim(), ["ddd, dd MMM yyyy HH:mm:ss zzz", "ddd, d MMM yyyy HH:mm:ss zzz", "r"],
            CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
            || DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed)
            ? parsed.UtcDateTime
            : null;
    }

    private async Task<JsonDocument?> GetPageAsync(
        TwilioConnectionConfig config, ProviderCredentials credentials, string pathAndQuery, Guid messageId, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            string reason;
            try
            {
                using var response = await client.GetAsync(config, credentials, pathAndQuery, ct);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    var body = await ReadBoundedAsync(response, ct);
                    try
                    {
                        return JsonDocument.Parse(body);
                    }
                    catch (JsonException)
                    {
                        LogLookup(logger, messageId, "twilio-lookup-bad-response");
                        return null;
                    }
                }

                reason = "twilio-http-" + status.ToString(CultureInfo.InvariantCulture);
                if (status is not (429 or >= 500 and < 600))
                {
                    LogLookup(logger, messageId, reason);
                    return null;
                }
            }
            catch (ArgumentException)
            {
                // A next_page_uri outside the subaccount: never followed.
                LogLookup(logger, messageId, "twilio-lookup-bad-response");
                return null;
            }
            catch (Exception e) when (!ct.IsCancellationRequested
                && e is HttpRequestException or IOException or OperationCanceledException or TimeoutException or InvalidDataException)
            {
                reason = "twilio-lookup-" + e.GetType().Name;
            }

            if (attempt >= 2)
            {
                LogLookup(logger, messageId, reason);
                return null;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    /// <summary>The connection's config and current credentials, or a Transient refusal (nothing was sent).</summary>
    private async Task<(TwilioConnectionConfig Config, ProviderCredentials Credentials)> PrepareAsync(
        ProviderConnectionContext connection, Guid messageId, CancellationToken ct)
    {
        if (connection.ConnectionId == Guid.Empty || connection.TenantId == Guid.Empty)
            throw Refused(ProviderFailureKind.Transient, "twilio-no-connection", messageId);
        if (TwilioConnectionConfig.TryParse(connection.Config, connection.Ownership) is not { } config)
            throw Refused(ProviderFailureKind.Transient, "twilio-config-invalid", messageId);
        try
        {
            var credentials = await secrets.GetAsync(connection.TenantId, connection.ConnectionId, connection.SecretVersion, ct);
            if (string.IsNullOrEmpty(credentials.TwilioAuthToken) && string.IsNullOrEmpty(credentials.TwilioApiKeySecret))
                throw Refused(ProviderFailureKind.Transient, "twilio-secret-unavailable", messageId);
            return (config, credentials);
        }
        // T2: the send never gets a cancellable token, so a cancellation here is a timeout of the secret read: before anything was sent,
        // Transient (never Unknown).
        // Patch after re-review (N1): the caller's own cancellation (the reaper's lookup passes its job token) propagates as itself.
        catch (Exception e) when (e is not ProviderSendException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Ids and the exception type only: never the exception's message.
            LogPrepareFailed(logger, messageId, "twilio-secret-unavailable", e.GetType().Name);
            throw new ProviderSendException(ProviderFailureKind.Transient, "twilio-secret-unavailable");
        }
    }

    private ProviderSendResult Accepted(byte[] body, Guid messageId)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && Text(root, "sid") is { Length: > 0 and <= 200 } sid)
                return new ProviderSendResult(sid, Segments(root));
        }
        catch (JsonException)
        {
        }

        // Twilio answered 2xx but not with a message: it may have accepted it. Unknown, never resent.
        throw Refused(ProviderFailureKind.Unknown, "twilio-bad-response", messageId);
    }

    /// <summary><c>num_segments</c>: Twilio sends it as a string ("1"); a number is accepted too. Null when absent or not positive.</summary>
    private static int? Segments(JsonElement root)
    {
        if (!root.TryGetProperty("num_segments", out var v))
            return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
            return n > 0 ? n : null;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && s > 0
            ? s
            : null;
    }

    /// <summary>Twilio's error <c>code</c> from an error body (digits only), or null. The body's text is never kept.</summary>
    internal static string? ErrorCode(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("code", out var code))
                return null;
            var text = code.ValueKind switch
            {
                JsonValueKind.Number when code.TryGetInt64(out var n) && n > 0 => n.ToString(CultureInfo.InvariantCulture),
                JsonValueKind.String => code.GetString(),
                _ => null,
            };
            return text is { Length: > 0 and <= 16 } && text.All(char.IsAsciiDigit) ? text : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static async Task<byte[]> ReadBoundedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return bytes.Length > MaxResponseBytes ? throw new InvalidDataException("The response is too large.") : bytes;
    }

    /// <summary>Failed before anything was sent (the same test as <see cref="ProviderCall.IsUnknownOutcome"/>).</summary>
    private static bool NotSent(HttpRequestException e) => e.HttpRequestError is HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    private ProviderSendException Refused(ProviderFailureKind kind, string code, Guid messageId, Exception? inner = null)
    {
        LogRefused(logger, messageId, kind, code, inner?.GetType().Name ?? "-");
        return new ProviderSendException(kind, code, inner);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Twilio send of {MessageId}: {Kind} ({Code}, {ExceptionType}).")]
    private static partial void LogRefused(ILogger logger, Guid messageId, ProviderFailureKind kind, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Twilio send of {MessageId}: {Code} ({ExceptionType}); not sent.")]
    private static partial void LogPrepareFailed(ILogger logger, Guid messageId, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Twilio lookup of {MessageId}: unknown ({Reason}).")]
    private static partial void LogLookup(ILogger logger, Guid messageId, string reason);
}
