using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// The classified outcome of one SendGrid provisioning call (Plan 4 Task 13), as <see cref="Twilio.TwilioCallResult"/>. Never carries SendGrid's
/// free text: only the HTTP status, which becomes a reason code (<see cref="SendGridProvisioningClient.ReasonCode"/>).
/// </summary>
public abstract record SendGridCallResult
{
    private SendGridCallResult() { }

    /// <summary>2xx with a JSON body (an object or, for lists, an array); <c>default</c> for a body-less 204.</summary>
    public sealed record Ok(JsonElement Body) : SendGridCallResult;

    /// <summary>404: no such resource.</summary>
    public sealed record NotFound : SendGridCallResult;

    /// <summary>Another 4xx: SendGrid refused the request.</summary>
    public sealed record Rejected(int Status) : SendGridCallResult;

    /// <summary>
    /// 401 or 403: SendGrid refused the key (or its scopes). <see cref="Status"/> tells them apart (Plan 5 Task 9 fix round 1): 401 is an unknown
    /// or revoked key; 403 can also mean a missing scope.
    /// </summary>
    public sealed record AuthFailed(int Status = 401) : SendGridCallResult;

    /// <summary>Provably not processed: a connection failure before the request was written, 429, or (GET only) a 5xx or timeout after a retry.</summary>
    public sealed record Unavailable : SendGridCallResult;

    /// <summary>A write whose outcome cannot be known (timeout, I/O error, 5xx, a 2xx that is not JSON): it may have been applied. Never retried blind.</summary>
    public sealed record Unknown : SendGridCallResult;
}

/// <summary>
/// The HTTP side of SendGrid onboarding provisioning (Plan 4 Task 13): subusers, their API keys, domain authentication and the signed event
/// webhook, always with the platform parent key (<see cref="MessagingProviders.SendGridParentApiKeyKey"/>), <c>on-behalf-of</c> the subuser for
/// the subuser's own resources. A singleton over <see cref="IHttpClientFactory"/>: named client <see cref="ClientName"/> (30 s, global constraint
/// for provisioning; no redirects; no retrying handler). Fixed base URL (<see cref="SendGridClient.BaseUri"/>, the parent account's region).
/// Writes (POST, PATCH, DELETE) are never retried here; their unclear outcomes are <see cref="SendGridCallResult.Unknown"/> and the caller looks
/// the object up before creating it again. GETs are retried once when SendGrid provably did not answer. Response bodies are capped at
/// <see cref="MaxResponseBytes"/> and parsed, never kept as text. Never logs; the key goes only into the Authorization header.
/// </summary>
public sealed class SendGridProvisioningClient(IHttpClientFactory http)
{
    public const string ClientName = "sendgrid-provisioning";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public const int MaxResponseBytes = 1024 * 1024;

    /// <summary>The <c>on-behalf-of</c> header (a subuser's username).</summary>
    public const string OnBehalfOfHeader = "on-behalf-of";

    /// <summary>A reason code for a SendGrid rejection: <c>sendgrid-http-{status}</c>. Never SendGrid's message text.</summary>
    public static string ReasonCode(SendGridCallResult.Rejected rejected) => "sendgrid-http-" + rejected.Status.ToString(CultureInfo.InvariantCulture);

    public async Task<SendGridCallResult> GetAsync(string parentKey, string? onBehalfOf, string pathAndQuery, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await SendAsync(HttpMethod.Get, parentKey, onBehalfOf, pathAndQuery, null, ct);
            if (result is not SendGridCallResult.Unavailable and not SendGridCallResult.Unknown || attempt >= 2)
                return result is SendGridCallResult.Unknown ? new SendGridCallResult.Unavailable() : result;
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    public Task<SendGridCallResult> PostAsync(string parentKey, string? onBehalfOf, string path, object body, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, parentKey, onBehalfOf, path, body, ct);

    public Task<SendGridCallResult> PatchAsync(string parentKey, string? onBehalfOf, string path, object body, CancellationToken ct) =>
        SendAsync(HttpMethod.Patch, parentKey, onBehalfOf, path, body, ct);

    public Task<SendGridCallResult> DeleteAsync(string parentKey, string? onBehalfOf, string path, CancellationToken ct) =>
        SendAsync(HttpMethod.Delete, parentKey, onBehalfOf, path, null, ct);

    /// <summary>The string member <paramref name="name"/> of <paramref name="element"/>, or null.</summary>
    public static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The member <paramref name="name"/> of <paramref name="element"/> as text: a string, or a number's digits; else null.</summary>
    public static string? Id(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.Number => v.GetRawText(), JsonValueKind.String => v.GetString(), _ => null }
            : null;

    /// <summary>The boolean member <paramref name="name"/>, or false.</summary>
    public static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private async Task<SendGridCallResult> SendAsync(HttpMethod method, string parentKey, string? onBehalfOf, string pathAndQuery, object? body, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(parentKey);
        if (!pathAndQuery.StartsWith("/v3/", StringComparison.Ordinal))
            throw new ArgumentException("A /v3/ path is required.", nameof(pathAndQuery));
        if (onBehalfOf is not null && (onBehalfOf.Length is 0 or > SendGridConnectionConfig.MaxSubuserLength
                                       || !onBehalfOf.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
            throw new ArgumentException("Not a subuser name.", nameof(onBehalfOf));
        using var request = new HttpRequestMessage(method, new Uri(SendGridClient.BaseUri(SendGridRegion.Global), pathAndQuery));
        if (body is not null)
            request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body))
            {
                Headers = { ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" } },
            };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", parentKey);
        if (onBehalfOf is not null)
            request.Headers.TryAddWithoutValidation(OnBehalfOfHeader, onBehalfOf);
        var write = method != HttpMethod.Get;
        try
        {
            using var response = await http.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            var bytes = await ReadBoundedAsync(response.Content, ct);
            if (bytes is null)
                return write ? new SendGridCallResult.Unknown() : new SendGridCallResult.Unavailable();
            if (status is >= 200 and < 300)
            {
                if (bytes.Length == 0 && (status == 204 || method == HttpMethod.Delete))
                    return new SendGridCallResult.Ok(default);
                try
                {
                    using var document = JsonDocument.Parse(bytes);
                    return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                        ? new SendGridCallResult.Ok(document.RootElement.Clone())
                        : write ? new SendGridCallResult.Unknown() : new SendGridCallResult.Unavailable();
                }
                catch (JsonException)
                {
                    return write ? new SendGridCallResult.Unknown() : new SendGridCallResult.Unavailable();
                }
            }

            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new SendGridCallResult.AuthFailed(status),
                HttpStatusCode.NotFound => new SendGridCallResult.NotFound(),
                HttpStatusCode.TooManyRequests => new SendGridCallResult.Unavailable(),
                _ when status is >= 400 and < 500 => new SendGridCallResult.Rejected(status),
                // A 5xx, a redirect (never followed) or anything else after a write: SendGrid may have applied it.
                _ => write ? new SendGridCallResult.Unknown() : new SendGridCallResult.Unavailable(),
            };
        }
        catch (HttpRequestException e) when (e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                                                 or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError)
        {
            return new SendGridCallResult.Unavailable();
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            return write ? new SendGridCallResult.Unknown() : new SendGridCallResult.Unavailable();
        }
    }

    /// <summary>The body, or null when it is longer than <see cref="MaxResponseBytes"/>.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxResponseBytes)
            return null;
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > MaxResponseBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
