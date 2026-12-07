using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Data;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-system-sms</c> (binding <c>crm:crm.sms.system_reply</c>, Task 12): sends the one-time opt-out confirmation or the HELP
/// reply, bypassing consent and quiet hours by design (TCPA allows the one confirmation and it must go out within minutes; CTIA requires
/// HELP to be answered). These texts never become a <c>crm.Message</c>: they cannot be counted as a first response, carry no marketing
/// content and get no footer. From the rooftop's crm SMS number. The event carries ids only (fix round 1, R36 M2): the confirmation's
/// recipient is the <c>ContactPoint</c> of its OptOut row, the HELP reply's the <c>To</c> of its <c>crm.SystemSmsRequest</c> row.
/// <para>
/// Plan 4 Task 2: the send is two-phase through <see cref="SystemSmsSender"/> (claim on a sibling context and commit, provider call with
/// no transaction open, outcome in a separate transaction), on a <c>crm.SystemSmsRequest</c> row (a confirmation's row is created on its
/// first claim). This consumer's own transaction (the inbox row) is left empty, so a failure after the provider call (even of the
/// outcome's commit) never resends on redelivery: the row is Sending and the reaper settles it. A Transient provider failure propagates
/// (the host retries); an unknown outcome does not. No sender number for the rooftop, or a row that is gone → logged and dropped.
/// </para>
/// <para>
/// Plan 4 Task 9 (spec 7.4, carrier opt-out fallback): the STOP confirmation is skipped when the resolved connection's config has
/// <c>providerHandlesStopReply = true</c> (the provider already answered the STOP): the row is closed with
/// <see cref="SystemSmsSender.ProviderHandlesStopReplyReason"/> and nothing is sent or metered. The opt-out itself was recorded by the inbound
/// handler either way. HELP replies are unaffected.
/// </para>
/// Texts:
/// <list type="bullet">
/// <item>Confirmation: <c>"{rooftop.name}: You're unsubscribed and will receive no more texts. Reply START to resubscribe."</c></item>
/// <item>HELP: <c>"{rooftop.name}: For help, call {rooftop.phone}. Reply STOP to opt out."</c></item>
/// </list>
/// Logs ids and the kind only, never the number or the text.
/// </summary>
public sealed partial class SystemSmsHandler(SystemSmsSender sender, ILogger<SystemSmsHandler> logger) : IIntegrationEventHandler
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

        var outcome = await sender.SendAsync(db, request, ct);
        LogHandled(logger, request.Kind, request.RequestId, outcome);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "System SMS ({Kind}) {RequestId} handled: {Outcome}.")]
    private static partial void LogHandled(ILogger logger, string kind, Guid requestId, SendOutcome outcome);
}
