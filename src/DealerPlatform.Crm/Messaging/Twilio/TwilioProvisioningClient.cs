using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>The Twilio API hosts provisioning talks to (global constraint: fixed base URLs, never a free URL).</summary>
public enum TwilioApiHost
{
    /// <summary><c>https://api.twilio.com</c>: accounts, addresses, phone numbers (2010-04-01).</summary>
    Api,

    /// <summary><c>https://messaging.twilio.com</c>: messaging services, sender pools, A2P brands and campaigns (v1).</summary>
    Messaging,

    /// <summary><c>https://trusthub.twilio.com</c>: customer profiles, trust products, end users, supporting documents (v1).</summary>
    TrustHub,
}

/// <summary>HTTP Basic credentials for one Twilio call. <see cref="ToString"/> never prints them.</summary>
public sealed record TwilioAuth(string User, string Password)
{
    public override string ToString() => "TwilioAuth(<redacted>)";
}

/// <summary>
/// The classified outcome of one Twilio call (Plan 4 Task 12). Never carries Twilio's free text: only the HTTP status and Twilio's numeric error
/// code, which may become a reason code (<see cref="TwilioProvisioningClient.ReasonCode"/>).
/// </summary>
public abstract record TwilioCallResult
{
    private TwilioCallResult() { }

    /// <summary>2xx with a JSON object body.</summary>
    public sealed record Ok(JsonElement Body) : TwilioCallResult;

    /// <summary>404: no such resource.</summary>
    public sealed record NotFound : TwilioCallResult;

    /// <summary>Another 4xx: Twilio refused the request; <see cref="Code"/> is its numeric error code when the body had one.</summary>
    public sealed record Rejected(int Status, string? Code) : TwilioCallResult;

    /// <summary>401: Twilio refused the credentials.</summary>
    public sealed record AuthFailed : TwilioCallResult;

    /// <summary>Provably not processed: a connection failure before the request was written, 429, or (GET only) a 5xx or timeout after a retry.</summary>
    public sealed record Unavailable : TwilioCallResult;

    /// <summary>A POST whose outcome cannot be known (timeout, I/O error, 5xx, a 2xx that is not JSON): it may have been applied. Never retried blind.</summary>
    public sealed record Unknown : TwilioCallResult;
}

/// <summary>
/// The HTTP side of Twilio onboarding provisioning (Plan 4 Task 12): subaccounts, Trust Hub, A2P brand and campaign, messaging services and
/// phone numbers. A singleton over <see cref="IHttpClientFactory"/>: named client <see cref="ClientName"/> (30 s timeout, global constraint for
/// Trust Hub and provisioning; no redirects; no retrying handler). POSTs are never retried here: creates are not idempotent, so the caller looks
/// an object up before creating it and treats <see cref="TwilioCallResult.Unknown"/> as "maybe created". GETs are retried once on 429, 5xx, a
/// connection failure or a timeout. Never logs; never puts a credential anywhere but the Authorization header; response bodies are parsed, never
/// kept as text.
/// </summary>
public sealed class TwilioProvisioningClient(IHttpClientFactory http)
{
    public const string ClientName = "twilio-provisioning";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>The most list pages a look-up reads.</summary>
    public const int MaxPages = 10;

    private const int MaxResponseBytes = 1024 * 1024;

    public static Uri BaseUri(TwilioApiHost host) => host switch
    {
        TwilioApiHost.Api => new Uri("https://api.twilio.com"),
        TwilioApiHost.Messaging => new Uri("https://messaging.twilio.com"),
        TwilioApiHost.TrustHub => new Uri("https://trusthub.twilio.com"),
        _ => throw new ArgumentOutOfRangeException(nameof(host), host, "Unknown Twilio host."),
    };

    /// <summary>
    /// A reason code for a Twilio rejection, fit for <c>LastError</c>: <c>twilio-{code}</c> when Twilio gave a numeric code (digits only, at most
    /// 8), else <c>twilio-http-{status}</c>. Never Twilio's message text.
    /// </summary>
    public static string ReasonCode(TwilioCallResult.Rejected rejected) =>
        rejected.Code is { Length: > 0 and <= 8 } code && code.All(char.IsAsciiDigit) ? "twilio-" + code : "twilio-http-" + rejected.Status;

    /// <summary>GETs <paramref name="pathAndQuery"/> on <paramref name="host"/>; retried once when Twilio provably did not answer.</summary>
    public async Task<TwilioCallResult> GetAsync(TwilioApiHost host, TwilioAuth auth, string pathAndQuery, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await SendAsync(HttpMethod.Get, host, auth, pathAndQuery, null, ct);
            if (result is not TwilioCallResult.Unavailable and not TwilioCallResult.Unknown || attempt >= 2)
                return result is TwilioCallResult.Unknown ? new TwilioCallResult.Unavailable() : result;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    /// <summary>POSTs <paramref name="form"/> to <paramref name="path"/> on <paramref name="host"/>, once.</summary>
    public Task<TwilioCallResult> PostAsync(
        TwilioApiHost host, TwilioAuth auth, string path, IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, host, auth, path, form, ct);

    /// <summary>DELETEs <paramref name="path"/> on <paramref name="host"/>, once (idempotent at Twilio: a second delete is a 404).</summary>
    public Task<TwilioCallResult> DeleteAsync(TwilioApiHost host, TwilioAuth auth, string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, host, auth, path, null, ct);

    /// <summary>
    /// Reads a list resource page by page (at most <see cref="MaxPages"/>) and returns the first item <paramref name="match"/> accepts: an
    /// <see cref="TwilioCallResult.Ok"/> with that item, <see cref="TwilioCallResult.NotFound"/> when every page was read without one, or the
    /// failing call's result. <paramref name="listKey"/> is the array's member (<c>accounts</c>, <c>results</c>, <c>services</c>...). Next pages come
    /// from <c>next_page_uri</c> (2010 API) or <c>meta.next_page_url</c> (v1), followed only on the same host.
    /// </summary>
    public async Task<TwilioCallResult> FindAsync(
        TwilioApiHost host, TwilioAuth auth, string pathAndQuery, string listKey, Func<JsonElement, bool> match, CancellationToken ct)
    {
        var next = pathAndQuery;
        for (var page = 0; page < MaxPages && next is not null; page++)
        {
            var result = await GetAsync(host, auth, next, ct);
            if (result is not TwilioCallResult.Ok ok)
                return result;
            if (ok.Body.TryGetProperty(listKey, out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && match(item))
                        return new TwilioCallResult.Ok(item.Clone());
            }
            else
                return new TwilioCallResult.Unavailable();
            next = NextPage(host, ok.Body);
        }

        return next is null ? new TwilioCallResult.NotFound() : new TwilioCallResult.Unavailable();
    }

    /// <summary>
    /// Plan 5 Task 8: reads every item of a list resource, page by page, up to <paramref name="maxItems"/> (never unbounded: at most
    /// <paramref name="maxItems"/> items and <see cref="MaxListPages"/> pages). <see cref="TwilioCallResult.Ok"/> (with no body) and the items read,
    /// with <c>Truncated</c> when the list has more than that; or the failing call's result and no items. Next pages as <see cref="FindAsync"/>.
    /// </summary>
    public async Task<(TwilioCallResult Result, IReadOnlyList<JsonElement> Items, bool Truncated)> ListAsync(
        TwilioApiHost host, TwilioAuth auth, string pathAndQuery, string listKey, int maxItems, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxItems);
        var items = new List<JsonElement>();
        string? next = pathAndQuery;
        for (var page = 0; page < MaxListPages && next is not null && items.Count < maxItems; page++)
        {
            var result = await GetAsync(host, auth, next, ct);
            if (result is not TwilioCallResult.Ok ok)
                return (result, [], false);
            if (!ok.Body.TryGetProperty(listKey, out var list) || list.ValueKind != JsonValueKind.Array)
                return (new TwilioCallResult.Unavailable(), [], false);
            items.AddRange(list.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Select(i => i.Clone()));
            next = NextPage(host, ok.Body);
        }

        var truncated = next is not null || items.Count > maxItems;
        return (new TwilioCallResult.Ok(default), items.Count > maxItems ? items.GetRange(0, maxItems) : items, truncated);
    }

    /// <summary>Plan 5 Task 8: the most pages <see cref="ListAsync"/> reads.</summary>
    public const int MaxListPages = 50;

    /// <summary>The boolean member <paramref name="name"/> of <paramref name="element"/> (JSON true, or the string "true"), else false.</summary>
    public static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && string.Equals(v.GetString(), "true", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The string member <paramref name="name"/> of <paramref name="element"/>, or null.</summary>
    public static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? NextPage(TwilioApiHost host, JsonElement body)
    {
        var next = Text(body, "next_page_uri");
        if (next is null && body.TryGetProperty("meta", out var meta))
            next = Text(meta, "next_page_url");
        if (string.IsNullOrEmpty(next))
            return null;
        if (Uri.TryCreate(next, UriKind.Absolute, out var absolute))
            return absolute.Host == BaseUri(host).Host && absolute.Scheme == Uri.UriSchemeHttps ? absolute.PathAndQuery : null;
        return next.StartsWith('/') ? next : null;
    }

    private async Task<TwilioCallResult> SendAsync(
        HttpMethod method, TwilioApiHost host, TwilioAuth auth, string pathAndQuery, IEnumerable<KeyValuePair<string, string>>? form, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(auth);
        if (!pathAndQuery.StartsWith('/') || pathAndQuery.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("A path on the host is required.", nameof(pathAndQuery));
        using var request = new HttpRequestMessage(method, new Uri(BaseUri(host), pathAndQuery));
        if (form is not null)
            request.Content = new FormUrlEncodedContent(form);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(auth.User + ":" + auth.Password)));
        // A write (POST or DELETE) may have been applied when its outcome is unclear.
        var post = method != HttpMethod.Get;
        try
        {
            using var response = await http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseContentRead, ct);
            var status = (int)response.StatusCode;
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            if (body.Length > MaxResponseBytes)
                return post ? new TwilioCallResult.Unknown() : new TwilioCallResult.Unavailable();
            if (status is >= 200 and < 300 && method == HttpMethod.Delete)
                return new TwilioCallResult.Ok(default);
            if (status is >= 200 and < 300)
            {
                try
                {
                    using var document = JsonDocument.Parse(body);
                    return document.RootElement.ValueKind == JsonValueKind.Object
                        ? new TwilioCallResult.Ok(document.RootElement.Clone())
                        : post ? new TwilioCallResult.Unknown() : new TwilioCallResult.Unavailable();
                }
                catch (JsonException)
                {
                    return post ? new TwilioCallResult.Unknown() : new TwilioCallResult.Unavailable();
                }
            }

            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new TwilioCallResult.AuthFailed(),
                HttpStatusCode.NotFound => new TwilioCallResult.NotFound(),
                HttpStatusCode.TooManyRequests => new TwilioCallResult.Unavailable(),
                _ when status is >= 400 and < 500 => new TwilioCallResult.Rejected(status, ErrorCode(body)),
                // A 5xx (or anything else) after a POST was written: Twilio may have applied it.
                _ => post ? new TwilioCallResult.Unknown() : new TwilioCallResult.Unavailable(),
            };
        }
        catch (HttpRequestException e) when (NotSent(e))
        {
            return new TwilioCallResult.Unavailable();
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            return post ? new TwilioCallResult.Unknown() : new TwilioCallResult.Unavailable();
        }
    }

    private static string? ErrorCode(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("code", out var code))
                return code.ValueKind switch
                {
                    JsonValueKind.Number => code.GetRawText(),
                    JsonValueKind.String => code.GetString(),
                    _ => null,
                };
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <summary>Failed before anything was sent (as <see cref="TwilioSmsProvider"/>).</summary>
    private static bool NotSent(HttpRequestException e) => e.HttpRequestError is HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;
}
