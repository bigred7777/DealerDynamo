using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The stub <see cref="ISmsProvider"/> (<c>Crm:Sms:Provider = Logging</c>): sends nothing and logs only the channel, the last two digits
/// of the number (as <c>**NN</c>) and a generated provider id. Never the body, the sender or the rest of the number.
/// </summary>
public sealed partial class LoggingSmsProvider(ILogger<LoggingSmsProvider> logger) : ISmsProvider
{
    public Task<ProviderSendResult> SendAsync(OutboundSms sms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sms);
        var id = "log-" + Guid.NewGuid().ToString("N");
        var masked = "**" + (sms.To.Length >= 2 ? sms.To[^2..] : "");
        LogSent(logger, "Sms", masked, id);
        return Task.FromResult(new ProviderSendResult(id));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stub provider accepted {Channel} message to {Recipient} as {ProviderMessageId}.")]
    private static partial void LogSent(ILogger logger, string channel, string recipient, string providerMessageId);
}
