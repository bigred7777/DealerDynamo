using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-messages</c> (queue <c>dp.crm-messages</c>, binding <c>crm:crm.message.queued</c>): sends the queued message with
/// <see cref="MessageService.SendQueuedAsync"/> inside the message transaction <c>ConsumerHost</c> opened (inbox row, then this handler,
/// then the host's save and commit). Consent is re-checked at send time; a message already sent or failed is skipped (status guard under
/// UPDLOCK), so a redelivery (absorbed by the inbox anyway) or a concurrent <c>crm.message.send</c> job never sends twice once the first
/// send has committed. A provider exception propagates: the host rolls back and puts the message on the retry queue. See
/// <see cref="MessageService.SendQueuedAsync"/> for the remaining at-least-once window. Stateless (singleton).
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
