using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-leads</c> (queue <c>dp.crm-leads</c>): runs <see cref="LeadProcessor.ProcessAsync"/> for every
/// <c>crm.lead.received</c>.
/// <para>
/// <b>Transaction.</b> <c>ConsumerHost</c> opens the message's transaction (inbox row + handler + save) before calling this handler, so
/// processing joins it (<see cref="LeadTransaction"/>, ambient case) and does not retry deadlocks itself: a deadlock victim's rollback
/// already took the inbox row with it, and only the host can start over. The 1205 propagates; <c>ConsumerHost.IsTransient</c> lists 1205,
/// so the message goes to the first retry queue without consuming a retry (and is parked only after <c>MaxTransientAge</c>). A
/// redelivery after a crash is absorbed by the inbox, and a second <c>crm.lead.received</c> for the same raw payload by the
/// processor's <c>Processed</c> check.
/// </para>
/// Accepts enum values as names or numbers (the outbox writes numbers; another producer may write names). An unknown payload version
/// throws (retried, then parked for an operator). Stateless (singleton).
/// </summary>
public sealed class LeadReceivedHandler(LeadProcessor processor) : IIntegrationEventHandler
{
    private static readonly JsonSerializerOptions Json = new(IntegrationEvent.JsonOptions) { Converters = { new JsonStringEnumConverter() } };

    public string Name => "crm-leads";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + LeadReceived.RoutingKey];

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        var lead = e.Payload.Deserialize<LeadReceived>(Json) ?? throw new InvalidOperationException("crm.lead.received without a payload.");
        if (lead.Version != LeadReceived.CurrentVersion)
            throw new NotSupportedException($"crm.lead.received payload version {lead.Version} is not supported.");
        await processor.ProcessAsync(db, lead, ct);
    }
}
