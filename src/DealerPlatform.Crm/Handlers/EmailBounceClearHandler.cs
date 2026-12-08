using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-email-bounce-clear</c> (binding <c>crm:crm.email.bounce_clear</c>; user decision 5, review fix round 1 I2): after staff
/// cleared an address's undeliverable flag and that has committed, asks the provider (<see cref="ISuppressionSync.OnBounceClearedAsync"/>) to
/// lift the address's <b>bounce</b> suppression only, so the next send is not silently dropped. Unsubscribes and spam reports are never
/// touched. The event carries the contact point id only; the address is read from the row (a soft-deleted row still names it). Nothing is
/// done when the row is gone, or when a point of the tenant with that address has been flagged again since (a new hard bounce: the address
/// is bad again). A provider failure propagates, so the consumer host retries (the DELETE is idempotent). Writes nothing. Logs ids only.
/// </summary>
public sealed partial class EmailBounceClearHandler(ISuppressionSync sync, ILogger<EmailBounceClearHandler> logger) : IIntegrationEventHandler
{
    public string Name => "crm-email-bounce-clear";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + CrmEvents.EmailBounceClear];

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(db);
        var payload = e.Payload.Deserialize<EmailBounceClearEvent>(IntegrationEvent.JsonOptions);
        if (payload is null || payload.CustomerEmailId == Guid.Empty)
            throw new InvalidOperationException("crm.email.bounce_clear without a contact point id.");

        var address = await db.Set<CustomerEmail>().IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == payload.CustomerEmailId).Select(x => x.Address).SingleOrDefaultAsync(ct);
        if (address is null)
        {
            LogSkipped(logger, payload.CustomerEmailId, "point-gone");
            return;
        }

        if (await db.Set<CustomerEmail>().AnyAsync(x => x.Address == address && x.UndeliverableAt != null, ct))
        {
            LogSkipped(logger, payload.CustomerEmailId, "flagged-again");
            return;
        }

        await sync.OnBounceClearedAsync(e.TenantId, address, ct);
        LogDone(logger, payload.CustomerEmailId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Email bounce clear for contact point {CustomerEmailId}: nothing to do ({Reason}).")]
    private static partial void LogSkipped(ILogger logger, Guid customerEmailId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Email bounce clear for contact point {CustomerEmailId}: done.")]
    private static partial void LogDone(ILogger logger, Guid customerEmailId);
}
