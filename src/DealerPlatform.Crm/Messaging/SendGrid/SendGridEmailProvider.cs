using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Sending;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// The SendGrid email adapter (Plan 4 Task 11, spec 7.1/7.2/7.8), registered keyed under <see cref="Data.Integration.ProviderKind.SendGrid"/>.
/// A singleton: HTTP through <see cref="SendGridClient"/> (named clients), the connection's API key through <see cref="ConnectionSecretReader"/>
/// (the connection's current version): the subuser's key, or (Plan 5 Task 9) the dealer's own key for a dealer-owned account, never with
/// <c>on-behalf-of</c> and never the parent key. Logs message ids and reason codes only: never an address, a subject, a body, a header value, a key
/// or a response body.
/// <para>
/// <b>Send</b>: <c>POST /v3/mail/send</c> with the subuser key: <c>personalizations[0].to</c>, <c>from</c> (the rooftop's From address with
/// its display name, <see cref="OutboundEmail.FromName"/>), <c>reply_to</c> (the rooftop's crm inbound address, <see cref="OutboundEmail.ReplyTo"/>,
/// so replies reach the existing email intake; omitted when the rooftop has none), <c>subject</c>, the HTML content, <c>headers</c> (the
/// RFC 8058 <c>List-Unsubscribe</c> / <c>List-Unsubscribe-Post</c> of marketing email, pointing at the Plan 3 <c>/u/{token}</c> endpoint
/// and its one-click POST) and <c>custom_args.dp_message_id</c> (our id, 32 hex digits, so events match the message). 202 with an
/// <c>X-Message-Id</c> → accepted, that id is the provider id (email counts one unit).
/// </para>
/// <para>
/// <b>Classification</b> (the provider contract of <see cref="IEmailProvider"/>; carried rule R3/R4/R15):
/// <list type="bullet">
/// <item>Transient only when SendGrid provably did not accept it: HTTP 429 or 5xx; a name resolution or connection failure before anything
/// was sent; or a problem found before the request (config, secret).</item>
/// <item>Permanent: any other 4xx (<c>sendgrid-http-{status}</c>), or a mail SendGrid would refuse as it stands (no subject).</item>
/// <item>Unknown for anything after the request may have been written: a timeout, an I/O error or reset while sending or reading, a 2xx
/// other than 202, a 202 without <c>X-Message-Id</c>, or any other status (1xx, 3xx).</item>
/// </list>
/// </para>
/// <para><b>Lookup</b> (the reaper): always Unknown, without a request (spec 7.1 / call 2: the Email Activity API is not used in v1).</para>
/// </summary>
public sealed partial class SendGridEmailProvider(SendGridClient client, ConnectionSecretReader secrets, ILogger<SendGridEmailProvider> logger) : IEmailProvider
{
    public const string MessageIdHeader = "X-Message-Id";

    /// <summary>The event webhook path of a route key (the URL set on the subuser's event webhook when provisioning).</summary>
    public static string EventsPath(string routeKey) => $"/webhooks/sendgrid/{routeKey}/events";

    public async Task<ProviderSendResult> SendAsync(ProviderConnectionContext connection, OutboundEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(email);
        var (config, apiKey) = await PrepareAsync(connection, email.MessageId, ct);
        if (string.IsNullOrWhiteSpace(email.Subject))
            throw Refused(ProviderFailureKind.Permanent, "sendgrid-no-subject", email.MessageId);
        if (string.IsNullOrWhiteSpace(email.ReplyTo))
            LogNoReplyTo(logger, email.MessageId);

        var body = Body(email);
        HttpResponseMessage response;
        try
        {
            response = await client.PostMailAsync(config.Region, apiKey, body, ct);
        }
        catch (HttpRequestException e) when (NotSent(e))
        {
            // Name resolution, connecting, TLS or proxy: nothing reached SendGrid.
            throw Refused(ProviderFailureKind.Transient, "sendgrid-connect-failed", email.MessageId, e);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            // The request may have reached SendGrid (a timeout, a reset while writing or reading): unknown, never resent automatically.
            throw Refused(ProviderFailureKind.Unknown, "sendgrid-no-response", email.MessageId, e);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var code = "sendgrid-http-" + status.ToString(CultureInfo.InvariantCulture);
            if (status == 202)
            {
                if (response.Headers.TryGetValues(MessageIdHeader, out var values) && values.ToList() is [var id]
                    && id.Trim() is { Length: > 0 and <= SendGridEventTranslator.MaxIdLength } trimmed && trimmed.All(c => c is > ' ' and < (char)127))
                    return new ProviderSendResult(trimmed);
                // Accepted, but we cannot tell which message it is: Unknown (never resent); events still match it by dp_message_id.
                throw Refused(ProviderFailureKind.Unknown, "sendgrid-no-message-id", email.MessageId);
            }

            if (status is 429 or >= 500 and < 600)
                throw Refused(ProviderFailureKind.Transient, code, email.MessageId);
            if (status is >= 400 and < 500)
                throw Refused(ProviderFailureKind.Permanent, code, email.MessageId);
            // Any other 2xx, a redirect (never followed) or an informational status: SendGrid may have accepted it.
            throw Refused(ProviderFailureKind.Unknown, code, email.MessageId);
        }
    }

    /// <summary>Spec call 2: no SendGrid lookup in v1. Unknown, which the reaper never resends.</summary>
    public Task<SendLookupResult> LookupAsync(ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct) =>
        Task.FromResult<SendLookupResult>(new SendLookupResult.Unknown());

    /// <summary>The <c>/v3/mail/send</c> JSON (UTF-8).</summary>
    internal static byte[] Body(OutboundEmail email)
    {
        var id = email.MessageId.ToString("N");
        var from = new JsonObject { ["email"] = email.From };
        if (!string.IsNullOrWhiteSpace(email.FromName))
            from["name"] = email.FromName.Trim();
        var root = new JsonObject
        {
            ["personalizations"] = new JsonArray(new JsonObject { ["to"] = new JsonArray(new JsonObject { ["email"] = email.To }) }),
            ["from"] = from,
            ["subject"] = email.Subject,
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text/html", ["value"] = email.HtmlBody }),
            ["custom_args"] = new JsonObject { [SendGridEventTranslator.MessageIdArg] = id },
        };
        if (!string.IsNullOrWhiteSpace(email.ReplyTo))
            root["reply_to"] = new JsonObject { ["email"] = email.ReplyTo.Trim() };
        if (email.Headers is { Count: > 0 } headers)
        {
            var h = new JsonObject();
            foreach (var (name, value) in headers)
                h[name] = value;
            root["headers"] = h;
        }

        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    /// <summary>The connection's config and the subuser key, or a Transient refusal (nothing was sent).</summary>
    private async Task<(SendGridConnectionConfig Config, string ApiKey)> PrepareAsync(ProviderConnectionContext connection, Guid messageId, CancellationToken ct)
    {
        if (connection.ConnectionId == Guid.Empty || connection.TenantId == Guid.Empty)
            throw Refused(ProviderFailureKind.Transient, "sendgrid-no-connection", messageId);
        // Plan 5 Task 9: a dealer-owned connection's config names no subuser (the send uses the connection's own key either way).
        if (SendGridConnectionConfig.TryParse(connection.Config, connection.Ownership) is not { } config)
            throw Refused(ProviderFailureKind.Transient, "sendgrid-config-invalid", messageId);
        try
        {
            var credentials = await secrets.GetAsync(connection.TenantId, connection.ConnectionId, connection.SecretVersion, ct);
            if (string.IsNullOrEmpty(credentials.SendGridApiKey))
                throw Refused(ProviderFailureKind.Transient, "sendgrid-secret-unavailable", messageId);
            return (config, credentials.SendGridApiKey);
        }
        // T2: the send never gets a cancellable token, so a cancellation here is a timeout of the secret read: before anything was sent,
        // Transient (never Unknown).
        // Patch after re-review (N1): the caller's own cancellation (the reaper's lookup passes its job token) propagates as itself.
        catch (Exception e) when (e is not ProviderSendException && !(e is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Ids and the exception type only: never the exception's message.
            LogPrepareFailed(logger, messageId, "sendgrid-secret-unavailable", e.GetType().Name);
            throw new ProviderSendException(ProviderFailureKind.Transient, "sendgrid-secret-unavailable");
        }
    }

    /// <summary>Failed before anything was sent (the same test as <see cref="ProviderCall.IsUnknownOutcome"/>).</summary>
    private static bool NotSent(HttpRequestException e) => e.HttpRequestError is HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

    private ProviderSendException Refused(ProviderFailureKind kind, string code, Guid messageId, Exception? inner = null)
    {
        LogRefused(logger, messageId, kind, code, inner?.GetType().Name ?? "-");
        return new ProviderSendException(kind, code, inner);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid send of {MessageId}: {Kind} ({Code}, {ExceptionType}).")]
    private static partial void LogRefused(ILogger logger, Guid messageId, ProviderFailureKind kind, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid send of {MessageId}: {Code} ({ExceptionType}); not sent.")]
    private static partial void LogPrepareFailed(ILogger logger, Guid messageId, string code, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "SendGrid send of {MessageId}: the rooftop has no crm inbound email address; sent without Reply-To (replies will not reach the CRM).")]
    private static partial void LogNoReplyTo(ILogger logger, Guid messageId);
}
