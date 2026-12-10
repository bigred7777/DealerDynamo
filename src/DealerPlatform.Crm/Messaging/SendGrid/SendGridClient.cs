using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>SendGrid's API regions (global constraint: a region is an enum with a fixed base URL, never a free URL).</summary>
public enum SendGridRegion { Global, Eu }

/// <summary>
/// A SendGrid connection's non-secret config (<c>integration.ProviderConnection.ConfigJson</c>, camelCase; Plan 4 Task 11, spec 7.3/7.4):
/// <list type="bullet">
/// <item><c>subuser</c>: the dealer group's subuser name (suppression calls go <c>on-behalf-of</c> it). ASCII letters, digits, <c>-</c>,
/// <c>_</c> and <c>.</c> only (it goes into a header). Plan 5 Task 9: read only for a platform-owned connection; a dealer-owned connection
/// (<see cref="ConnectionOwnership.Dealer"/>) is the dealer's own account, has no subuser (<see cref="Subuser"/> null) and is called with its
/// own key and no <c>on-behalf-of</c>, so a stray <c>subuser</c> member there is never read.</item>
/// <item><c>region</c>: <see cref="SendGridRegion"/>, default Global.</item>
/// <item><c>eventWebhookPublicKey</c>: the subuser's signed event webhook verification key, as SendGrid shows it (base64 of the DER
/// SubjectPublicKeyInfo of a P-256 key). Not secret, so it lives here (spec 7.4), not in the connection secret.</item>
/// <item><c>previousEventWebhookPublicKey</c> and <c>previousEventWebhookPublicKeyRetiredAt</c> (ISO 8601, UTC): set by whoever rotates
/// the key; the previous key still verifies for <see cref="RetiredKeyGrace"/> after it was retired (global constraint: 24 h).</item>
/// </list>
/// <see cref="ToString"/> prints the region only.
/// </summary>
public sealed record SendGridConnectionConfig(
    string? Subuser, SendGridRegion Region, string? EventWebhookPublicKey, string? PreviousEventWebhookPublicKey, DateTime? PreviousKeyRetiredAt)
{
    public const int MaxSubuserLength = 64;

    /// <summary>How long a rotated-out event webhook key still verifies (global constraint).</summary>
    public static readonly TimeSpan RetiredKeyGrace = TimeSpan.FromHours(24);

    /// <summary>
    /// The config, or null when the region is unknown or, for a platform-owned connection (<paramref name="ownership"/>, the default), the subuser
    /// is missing or malformed. A dealer-owned connection's config has no subuser (Plan 5 Task 9).
    /// </summary>
    public static SendGridConnectionConfig? TryParse(JsonElement config, ConnectionOwnership ownership = ConnectionOwnership.Platform)
    {
        if (config.ValueKind != JsonValueKind.Object)
            return null;
        string? subuser = null;
        if (ownership != ConnectionOwnership.Dealer)
        {
            if (Text(config, "subuser") is not { Length: > 0 and <= MaxSubuserLength } named
                || !named.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                return null;
            subuser = named;
        }
        var region = SendGridRegion.Global;
        if (config.TryGetProperty("region", out var r) && r.ValueKind != JsonValueKind.Null)
        {
            var name = r.ValueKind == JsonValueKind.String ? r.GetString() : null;
            var match = Enum.GetNames<SendGridRegion>().FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
                return null;
            region = Enum.Parse<SendGridRegion>(match);
        }

        DateTime? retiredAt = Text(config, "previousEventWebhookPublicKeyRetiredAt") is { Length: > 0 } at
            && DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.UtcDateTime
            : null;
        return new SendGridConnectionConfig(subuser, region, Text(config, "eventWebhookPublicKey"), Text(config, "previousEventWebhookPublicKey"), retiredAt);
    }

    /// <summary>
    /// The keys a webhook signature may have been made with at <paramref name="nowUtc"/>: the current key, then the previous one while it
    /// was retired less than <see cref="RetiredKeyGrace"/> ago (a previous key without a retirement time is never used).
    /// </summary>
    public IReadOnlyList<string> VerificationKeys(DateTime nowUtc)
    {
        var keys = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(EventWebhookPublicKey))
            keys.Add(EventWebhookPublicKey);
        if (!string.IsNullOrWhiteSpace(PreviousEventWebhookPublicKey) && PreviousKeyRetiredAt is { } retired && nowUtc - retired < RetiredKeyGrace)
            keys.Add(PreviousEventWebhookPublicKey);
        return keys;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()?.Trim() : null;

    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append("Region = ").Append(Region);
        return true;
    }
}

/// <summary>
/// The SendGrid suppression lists the suppression sync may clear (spec 7.4): the global unsubscribe (<c>DELETE
/// /v3/asm/suppressions/global/{email}</c>) and bounces (<c>DELETE /v3/suppression/bounces/{email}</c>); never <c>spam_reports</c>.
/// </summary>
public enum SendGridSuppressionList { Unsubscribes, Bounces }

/// <summary>
/// The HTTP side of the SendGrid adapter (Plan 4 Task 11). The adapter is a keyed singleton, so this takes <see cref="IHttpClientFactory"/>
/// and asks for a named client per call: <see cref="SendClientName"/> (10 s timeout, global constraint; no retrying handler: a send POST is
/// never retried automatically) and <see cref="ApiClientName"/> (30 s; the idempotent suppression DELETEs). Base URLs are fixed per
/// <see cref="SendGridRegion"/>. Authentication is a bearer API key: the subuser's own key for sends, the platform parent key with
/// <c>on-behalf-of</c> the subuser for suppression calls; for a dealer-owned account (Plan 5 Task 9) the dealer's own key for both, with no
/// <c>on-behalf-of</c>. Never logs; never puts a credential anywhere but the Authorization header, nor an
/// address anywhere but the request.
/// </summary>
public sealed class SendGridClient(IHttpClientFactory http)
{
    public const string SendClientName = "sendgrid-send";
    public const string ApiClientName = "sendgrid-api";

    public static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan ApiTimeout = TimeSpan.FromSeconds(30);

    public const string MailSendPath = "/v3/mail/send";

    /// <summary>SendGrid's v3 base URL for <paramref name="region"/>.</summary>
    public static Uri BaseUri(SendGridRegion region) => region switch
    {
        SendGridRegion.Global => new Uri("https://api.sendgrid.com"),
        SendGridRegion.Eu => new Uri("https://api.eu.sendgrid.com"),
        _ => throw new ArgumentOutOfRangeException(nameof(region), region, "Unknown SendGrid region."),
    };

    /// <summary>The path of one address on a suppression list (the address escaped as one path segment).</summary>
    public static string SuppressionPath(SendGridSuppressionList list, string email) => list switch
    {
        // Fix round 1 (I1): the global unsubscribe is removed through the ASM route (204; supports on-behalf-of).
        SendGridSuppressionList.Unsubscribes => "/v3/asm/suppressions/global/",
        SendGridSuppressionList.Bounces => "/v3/suppression/bounces/",
        _ => throw new ArgumentOutOfRangeException(nameof(list), list, "Only the unsubscribe and bounce lists are ever cleared."),
    } + Uri.EscapeDataString(email);

    /// <summary>POSTs the mail JSON to <c>/v3/mail/send</c> on the send client with the subuser's key. The caller classifies the outcome.</summary>
    public Task<HttpResponseMessage> PostMailAsync(SendGridRegion region, string apiKey, byte[] json, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(apiKey);
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri(region), MailSendPath))
        {
            Content = new ByteArrayContent(json) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } } },
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        // T5: a fresh connection per send, so a stale pooled connection can never make the handler replay the POST.
        request.Headers.ConnectionClose = true;
        return http.CreateClient(SendClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }

    /// <summary>
    /// DELETEs <paramref name="email"/> from an account's <paramref name="list"/>: with the parent key <c>on-behalf-of</c> the subuser
    /// (<paramref name="onBehalfOf"/>), or (Plan 5 Task 9) with a dealer's own key and <paramref name="onBehalfOf"/> null: no header at all.
    /// </summary>
    public Task<HttpResponseMessage> DeleteSuppressionAsync(
        SendGridRegion region, string apiKey, string? onBehalfOf, SendGridSuppressionList list, string email, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(apiKey);
        if (onBehalfOf is not null)
            ArgumentException.ThrowIfNullOrEmpty(onBehalfOf);
        ArgumentException.ThrowIfNullOrEmpty(email);
        var request = new HttpRequestMessage(HttpMethod.Delete, new Uri(BaseUri(region), SuppressionPath(list, email)));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (onBehalfOf is not null)
            request.Headers.TryAddWithoutValidation("on-behalf-of", onBehalfOf);
        return http.CreateClient(ApiClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
    }
}
