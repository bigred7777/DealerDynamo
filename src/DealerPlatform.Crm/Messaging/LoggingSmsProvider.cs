using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The stub <see cref="ISmsProvider"/> (<c>Crm:Sms:Provider = Logging</c>): sends nothing and logs only the channel, the last two digits
/// of the number (as <c>**NN</c>) and a generated provider id. Never the body, the sender or the rest of the number. Remembers its sends in
/// memory (per host instance, bounded) so <see cref="LookupAsync"/> answers Found or NotFound by message id (Plan 4 Task 2).
/// </summary>
public sealed partial class LoggingSmsProvider(ILogger<LoggingSmsProvider> logger) : ISmsProvider
{
    private readonly StubSendLog _sent = new();

    public Task<ProviderSendResult> SendAsync(Providers.ProviderConnectionContext connection, OutboundSms sms, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sms);
        var id = "log-" + Guid.NewGuid().ToString("N");
        var masked = "**" + (sms.To.Length >= 2 ? sms.To[^2..] : "");
        _sent.Record(sms.MessageId, id);
        LogSent(logger, "Sms", masked, id);
        return Task.FromResult(new ProviderSendResult(id));
    }

    public Task<SendLookupResult> LookupAsync(Providers.ProviderConnectionContext connection, SendLookup lookup, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        return Task.FromResult(_sent.Lookup(lookup.MessageId));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Stub provider accepted {Channel} message to {Recipient} as {ProviderMessageId}.")]
    private static partial void LogSent(ILogger logger, string channel, string recipient, string providerMessageId);
}
