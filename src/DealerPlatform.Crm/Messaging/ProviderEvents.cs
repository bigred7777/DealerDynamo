using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The common delivery event a provider's callback translator produces (Plan 4 spec 7.2: <c>DeliveryStatusChanged</c>): the provider's
/// message id, our <c>crm.Message</c> or <c>crm.SystemSmsRequest</c> id when the callback carries it (Twilio's <c>m</c> query parameter), the
/// status as ours (<see cref="DeliveryStatus.Sent"/>, <see cref="DeliveryStatus.Delivered"/> or <see cref="DeliveryStatus.Failed"/>) and the
/// provider's error code (digits only, never text). <see cref="EventId"/> is the dedupe key (<see cref="ProviderEventReceipt"/>). Ids only.
/// </summary>
public sealed record DeliveryStatusChanged(
    ProviderKind Provider, string EventId, string ProviderMessageId, Guid? OurId, DeliveryStatus Status, string? ErrorCode)
{
    /// <summary>
    /// The connection whose webhook delivered the event (set by the endpoint from the route key). A send claimed on another connection
    /// (<c>ConnectionId</c> recorded at claim) is never changed by it.
    /// </summary>
    public Guid? ConnectionId { get; init; }
}

/// <summary>
/// The common inbound event (spec 7.2: <c>InboundSms</c>): the text as <see cref="InboundSms"/>, with the provider and the dedupe key
/// (Twilio: the inbound <c>MessageSid</c>). Personal data: prints the provider and event id only.
/// </summary>
public sealed record InboundSmsReceived(ProviderKind Provider, string EventId, InboundSms Sms)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Provider = ").Append(Provider).Append(", EventId = ").Append(EventId);
        return true;
    }
}

/// <summary>Callback dedupe (Plan 4 Task 9): <c>integration.ProviderEventReceipt</c>, written in the caller's transaction.</summary>
public static class ProviderEventReceipts
{
    /// <summary>
    /// Records that the tenant of <paramref name="db"/> processed (<paramref name="provider"/>, <paramref name="eventId"/>), in the caller's
    /// open transaction: true the first time, false when it was already recorded (a redelivered callback). A concurrent duplicate waits for
    /// the first one's transaction and then reads as already recorded.
    /// </summary>
    public static async Task<bool> TryRecordAsync(PlatformDbContext db, ProviderKind provider, string eventId, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A callback receipt needs a tenant context.");
        var id = eventId.Length > ProviderEventReceipt.MaxEventIdLength ? eventId[..ProviderEventReceipt.MaxEventIdLength] : eventId;
        var actor = db.Tenant.UserId;
        var rows = await db.Database.SqlQuery<bool>($"""
            BEGIN TRY
                INSERT integration.ProviderEventReceipt (Id, TenantId, Provider, EventId, ReceivedAt, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({Guid.NewGuid()}, {tenantId}, {provider.ToString()}, {id}, {now}, {now}, {now}, {actor}, {actor});
                SELECT CAST(1 AS bit) AS Value;
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
                SELECT CAST(0 AS bit) AS Value;
            END CATCH
            """).ToListAsync(ct);
        return rows.Single();
    }
}
