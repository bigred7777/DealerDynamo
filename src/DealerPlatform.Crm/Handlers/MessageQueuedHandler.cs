using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-messages</c> (queue <c>dp.crm-messages</c>, binding <c>crm:crm.message.queued</c>): sends the queued message with
/// <see cref="MessageService.SendQueuedAsync"/>, the two-phase send (Plan 4 Task 1). The claim and the outcome commit in transactions of
/// their own on new contexts; the message transaction <c>ConsumerHost</c> opened holds only its inbox row, and the provider is called with no
/// transaction open on the send's contexts. A redelivery (absorbed by the inbox anyway) or a concurrent <c>crm.message.send</c> job finds
/// the message no longer Queued once claimed and skips it, so a failure after the provider call never resends. A Transient provider failure
/// puts the message back to Queued and propagates: the host rolls back its inbox row and puts the message on the retry queue. Stateless
/// (singleton).
/// </summary>
public sealed class MessageQueuedHandler(MessageService messages) : IIntegrationEventHandler
{
    public string Name => "crm-messages";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + CrmEvents.MessageQueued];

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        var payload = e.Payload.Deserialize<MessageQueuedEvent>(IntegrationEvent.JsonOptions);
        if (payload is null || payload.MessageId == Guid.Empty)
            throw new InvalidOperationException("crm.message.queued without a message id.");
        await messages.SendQueuedAsync(db, payload.MessageId, ct);
    }
}
