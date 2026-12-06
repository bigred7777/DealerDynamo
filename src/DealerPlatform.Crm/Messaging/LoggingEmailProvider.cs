using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The stub <see cref="IEmailProvider"/> (<c>Crm:Email:Provider = Logging</c>): sends nothing and logs only the channel, the recipient's
/// domain, the names of any extra headers and a generated provider id. Never the body, subject, sender, header values (an unsubscribe
/// URL carries a token) or the recipient's local part.
/// </summary>
public sealed partial class LoggingEmailProvider(ILogger<LoggingEmailProvider> logger) : IEmailProvider
{
    public Task<ProviderSendResult> SendAsync(OutboundEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(email);
        var id = "log-" + Guid.NewGuid().ToString("N");
        var at = email.To.LastIndexOf('@');
        var domain = at >= 0 && at < email.To.Length - 1 ? email.To[(at + 1)..] : "?";
        var headers = email.Headers is { Count: > 0 } h ? string.Join(",", h.Keys.Order(StringComparer.OrdinalIgnoreCase)) : "none";
        LogSent(logger, "Email", domain, headers, id);
        return Task.FromResult(new ProviderSendResult(id));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stub provider accepted {Channel} message to {Recipient} (extra headers: {HeaderNames}) as {ProviderMessageId}.")]
    private static partial void LogSent(ILogger logger, string channel, string recipient, string headerNames, string providerMessageId);
}
