using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-system-sms</c> (binding <c>crm:crm.sms.system_reply</c>, Task 12): sends the one-time opt-out confirmation or the HELP
/// reply straight through <see cref="ISmsProvider"/>, bypassing consent and quiet hours by design (TCPA allows the one confirmation and it
/// must go out within minutes; CTIA requires HELP to be answered). These texts never become a <c>crm.Message</c>: they cannot be counted as
/// a first response, carry no marketing content and get no footer. From the rooftop's crm SMS number; the request id is the provider's
/// idempotency key (a redelivery is absorbed by the inbox). The event carries ids only (fix round 1, R36 M2): the confirmation's recipient
/// is the <c>ContactPoint</c> of its OptOut row, the HELP reply's the <c>To</c> of its <c>crm.SystemSmsRequest</c> row, which is locked
/// (UPDLOCK) and marked <c>SentAt</c> in this transaction, so a HELP is sent at most once per inbound message even if the event is
/// delivered again. No sender number for the rooftop, or a row that is gone → logged and dropped.
/// A provider exception propagates (the host retries). Texts:
/// <list type="bullet">
/// <item>Confirmation: <c>"{rooftop.name}: You're unsubscribed and will receive no more texts. Reply START to resubscribe."</c></item>
/// <item>HELP: <c>"{rooftop.name}: For help, call {rooftop.phone}. Reply STOP to opt out."</c></item>
/// </list>
/// Logs ids and the kind only, never the number or the text.
/// </summary>
public sealed partial class SystemSmsHandler(ISmsProvider sms, ILogger<SystemSmsHandler> logger) : IIntegrationEventHandler
{
    public string Name => "crm-system-sms";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + CrmEvents.SystemSmsRequested];

    public static string ConfirmationText(string? rooftopName) =>
        $"{rooftopName}: You're unsubscribed and will receive no more texts. Reply START to resubscribe.";

    public static string HelpText(string? rooftopName, string? rooftopPhone) =>
        $"{rooftopName}: For help, call {rooftopPhone}. Reply STOP to opt out.";

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        var request = e.Payload.Deserialize<SystemSmsRequestedEvent>(IntegrationEvent.JsonOptions);
        if (request is null || request.RequestId == Guid.Empty)
            throw new InvalidOperationException("crm.sms.system_reply without a request id.");

        string? to = null;
        SystemSmsRequest? help = null;
        switch (request.Kind)
        {
            case SystemSmsKinds.OptOutConfirmation when request.ConsentId is { } consentId:
                to = await db.Set<ContactConsent>().AsNoTracking()
                    .Where(c => c.Id == consentId && c.Channel == ContactChannel.Sms && c.Status == ConsentStatus.OptOut)
                    .Select(c => c.ContactPoint).SingleOrDefaultAsync(ct);
                break;
            case SystemSmsKinds.Help when request.SystemSmsRequestId is { } requestRowId:
                help = await db.Set<SystemSmsRequest>()
                    .FromSql($"SELECT * FROM crm.SystemSmsRequest WITH (UPDLOCK, ROWLOCK) WHERE Id = {requestRowId}")
                    .SingleOrDefaultAsync(ct);
                if (help?.SentAt is not null)
                {
                    LogAlreadySent(logger, request.RequestId);
                    return;
                }

                to = help?.To;
                break;
        }

        if (to is null)
        {
            LogUnknownKind(logger, request.RequestId);
            return;
        }

        var from = await MessageService.SenderAddressAsync(db, request.RooftopId, ContactChannel.Sms, ct);
        if (from is null)
        {
            LogNoSender(logger, request.RequestId, request.RooftopId);
            return;
        }

        var name = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == request.RooftopId).Select(r => r.Name).SingleOrDefaultAsync(ct);
        var text = request.Kind switch
        {
            SystemSmsKinds.OptOutConfirmation => ConfirmationText(name),
            SystemSmsKinds.Help => HelpText(name, from),
            _ => null,
        };
        if (text is null)
        {
            LogUnknownKind(logger, request.RequestId);
            return;
        }

        await sms.SendAsync(new OutboundSms(request.RequestId, from, to, text), ct);
        // Marked after the provider call, in memory; the host's save commits it with the inbox row.
        help?.SentAt = DateTime.UtcNow;
        LogSent(logger, request.Kind, request.RequestId);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS {RequestId}: rooftop {RooftopId} has no crm SMS number; not sent.")]
    private static partial void LogNoSender(ILogger logger, Guid requestId, Guid rooftopId);

    [LoggerMessage(Level = LogLevel.Information, Message = "System SMS {RequestId} was already sent; nothing to do.")]
    private static partial void LogAlreadySent(ILogger logger, Guid requestId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "System SMS {RequestId} has an unknown kind or its row is gone; not sent.")]
    private static partial void LogUnknownKind(ILogger logger, Guid requestId);

    [LoggerMessage(Level = LogLevel.Information, Message = "System SMS ({Kind}) {RequestId} sent.")]
    private static partial void LogSent(ILogger logger, string kind, Guid requestId);
}
