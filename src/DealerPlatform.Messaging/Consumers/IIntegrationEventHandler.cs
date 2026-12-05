using DealerPlatform.Data;

namespace DealerPlatform.Messaging.Consumers;

/// <summary>
/// Handles integration events for one consumer. Stateless and registered as a singleton: everything per message
/// (tenant, DbContext) arrives through <see cref="HandleAsync"/>'s <c>db</c>, which is scoped to that one message.
/// </summary>
public interface IIntegrationEventHandler
{
    /// <summary>Queue is "dp.{Name}"; also the inbox <c>Consumer</c> value. Max 100 chars.</summary>
    string Name { get; }

    /// <summary>"{exchange}:{routingKeyPattern}" bindings.</summary>
    IReadOnlyList<string> Bindings { get; }

    /// <summary>
    /// Runs inside the message's transaction on a context carrying the message's tenant. Do not commit or roll back
    /// the transaction; the host saves the context after this returns. Throwing triggers retry/parking.
    /// </summary>
    Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct);
}
