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
/// Consumer <c>crm-email-suppression</c> (binding <c>crm:crm.email.suppression_sync</c>, Plan 4 Task 11, spec 7.4): after a Written email
/// opt-in has committed, asks the provider (<see cref="ISuppressionSync"/>) to lift the address's unsubscribe and bounce suppressions. The
/// event carries the consent id only; the address is read from the row. Nothing is done when the row is gone or is not a Written email
/// OptIn, or when the address's latest consent is no longer an OptIn (the customer opted out again before this ran: the suppressions stay).
/// A provider failure propagates, so the consumer host retries the event (the calls are idempotent); the consent itself was never at risk.
/// Writes nothing. Logs ids only, never the address.
/// </summary>
public sealed partial class EmailSuppressionSyncHandler(ISuppressionSync sync, ILogger<EmailSuppressionSyncHandler> logger) : IIntegrationEventHandler
{
    public string Name => "crm-email-suppression";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + CrmEvents.EmailSuppressionSync];

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        ArgumentNullException.ThrowIfNull(db);
        var payload = e.Payload.Deserialize<EmailSuppressionSyncEvent>(IntegrationEvent.JsonOptions);
        if (payload is null || payload.ConsentId == Guid.Empty)
            throw new InvalidOperationException("crm.email.suppression_sync without a consent id.");

        var consent = await db.Set<ContactConsent>().AsNoTracking()
            .Where(c => c.Id == payload.ConsentId)
            .Select(c => new { c.Channel, c.Status, c.Basis, c.ContactPoint })
            .SingleOrDefaultAsync(ct);
        if (consent is not { Channel: ContactChannel.Email, Status: ConsentStatus.OptIn, Basis: ConsentBasis.Written })
        {
            LogSkipped(logger, payload.ConsentId, "not-a-written-email-opt-in");
            return;
        }

        var latest = await ConsentQueries.LatestPerContactPoint(
                db.Set<ContactConsent>().Where(c => c.Channel == ContactChannel.Email && c.ContactPoint == consent.ContactPoint))
            .AsNoTracking().Select(c => (ConsentStatus?)c.Status).FirstOrDefaultAsync(ct);
        if (latest != ConsentStatus.OptIn)
        {
            LogSkipped(logger, payload.ConsentId, "opted-out-since");
            return;
        }

        await sync.OnOptInAsync(e.TenantId, consent.ContactPoint, ct);
        LogSynced(logger, payload.ConsentId);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Email suppression sync for consent {ConsentId}: nothing to do ({Reason}).")]
    private static partial void LogSkipped(ILogger logger, Guid consentId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Email suppression sync for consent {ConsentId}: done.")]
    private static partial void LogSynced(ILogger logger, Guid consentId);
}
