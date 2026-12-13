using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Identity;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// An account email that was not sent. <see cref="Code"/> says why (<c>sendgrid-http-{status}</c>, <c>sendgrid-timeout</c>,
/// <c>sendgrid-connect-failed</c>, <c>sendgrid-no-response</c>); the message carries only the code, never the recipient, the link or a key,
/// and there is no inner exception. Not an <see cref="OperationCanceledException"/>, so every caller's "not sent" path catches it.
/// </summary>
public sealed class AccountEmailSendException(string code) : Exception($"The account email was not sent ({code}).")
{
    public string Code { get; } = code;
}

/// <summary>
/// User management Task 1 (spec U16): sends account emails through the platform's own SendGrid account (<see cref="AccountEmailOptions"/>),
/// with the CRM's tenant-free <see cref="SendGridClient"/> (its send client: 10 s, never retried, no request logging, no redirects). The
/// message is the subject, a plain-text and a simple HTML body from <see cref="AccountEmailText"/>, with click, open, subscription and Google Analytics
/// tracking off, so the link (which carries a token) is never rewritten and nothing is added to the message.
/// <para>
/// Any 2xx is sent. Anything else throws <see cref="AccountEmailSendException"/>: another status (<c>sendgrid-http-{status}</c>), the client's
/// timeout (<c>sendgrid-timeout</c>), a failure before anything was sent (<c>sendgrid-connect-failed</c>) or after the request may have
/// been written (<c>sendgrid-no-response</c>). A cancellation of the caller's own token propagates as itself. The callers treat a failure as
/// "not sent" (a second send issues a new link that voids the first).
/// </para>
/// Logs the kind, the recipient's domain and the code or exception type only: never the address, the link, the key or a response body.
/// </summary>
public sealed partial class SendGridAccountEmailSender(SendGridClient client, AccountEmailOptions options, ILogger<SendGridAccountEmailSender> logger)
    : IAccountEmailSender
{
    public async Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        var domain = RecipientDomain(email.To);
        var body = Body(email, options);

        HttpResponseMessage response;
        try
        {
            response = await client.PostMailAsync(options.Region, options.ApiKey, body, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or TimeoutException)
        {
            var code = e switch
            {
                OperationCanceledException or TimeoutException => "sendgrid-timeout",
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
                    or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError } => "sendgrid-connect-failed",
                _ => "sendgrid-no-response",
            };
            LogNotSent(logger, email.Kind, domain, code, e.GetType().Name);
            throw new AccountEmailSendException(code);
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300)
            {
                LogSent(logger, email.Kind, domain);
                return;
            }

            var code = "sendgrid-http-" + status.ToString(CultureInfo.InvariantCulture);
            LogNotSent(logger, email.Kind, domain, code, "-");
            throw new AccountEmailSendException(code);
        }
    }

    /// <summary>The <c>/v3/mail/send</c> JSON (UTF-8): plain text before HTML, as SendGrid requires.</summary>
    internal static byte[] Body(AccountEmail email, AccountEmailOptions options)
    {
        var message = AccountEmailText.Render(email);
        var root = new JsonObject
        {
            ["personalizations"] = new JsonArray(new JsonObject { ["to"] = new JsonArray(new JsonObject { ["email"] = email.To }) }),
            ["from"] = new JsonObject { ["email"] = options.FromAddress, ["name"] = options.FromName },
            ["subject"] = message.Subject,
            ["content"] = new JsonArray(
                new JsonObject { ["type"] = "text/plain", ["value"] = message.Text },
                new JsonObject { ["type"] = "text/html", ["value"] = message.Html }),
            ["tracking_settings"] = new JsonObject
            {
                ["click_tracking"] = new JsonObject { ["enable"] = false, ["enable_text"] = false },
                ["open_tracking"] = new JsonObject { ["enable"] = false },
                ["subscription_tracking"] = new JsonObject { ["enable"] = false },
                ["ganalytics"] = new JsonObject { ["enable"] = false },
            },
        };
        return JsonSerializer.SerializeToUtf8Bytes(root);
    }

    private static string RecipientDomain(string to)
    {
        var at = to.LastIndexOf('@');
        return at >= 0 && at < to.Length - 1 ? to[(at + 1)..].ToLowerInvariant() : "(invalid)";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Account email of kind {Kind} to a recipient at {RecipientDomain} was sent.")]
    private static partial void LogSent(ILogger logger, AccountEmailKind kind, string recipientDomain);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account email of kind {Kind} to a recipient at {RecipientDomain} was not sent ({Code}, {ExceptionType}).")]
    private static partial void LogNotSent(ILogger logger, AccountEmailKind kind, string recipientDomain, string code, string exceptionType);
}
