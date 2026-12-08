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

/// <summary>What a provider's email event reports (Plan 4 Task 11, spec 7.2 <c>EmailEvent</c> / 7.4's SendGrid table).</summary>
public enum EmailEventKind
{
    /// <summary>The provider accepted the message (SendGrid <c>processed</c>): proof of acceptance, status Sent.</summary>
    Processed,

    /// <summary>Delivery was postponed (SendGrid <c>deferred</c>): no change (still Sent); still proof of acceptance.</summary>
    Deferred,

    /// <summary>The receiving server accepted it: <see cref="DeliveryStatus.Delivered"/>.</summary>
    Delivered,

    /// <summary>
    /// A bounce that is not of type <c>blocked</c>: Failed (<c>bounce</c>). It is a hard bounce, which also marks the address undeliverable,
    /// only when the provider says so (<see cref="EmailEvent.HardBounce"/>: SendGrid type <c>bounce</c>).
    /// </summary>
    Bounce,

    /// <summary>A bounce of type <c>blocked</c>: Failed (<c>blocked</c>), retry-safe later (never resent automatically).</summary>
    Blocked,

    /// <summary>The provider did not send it (SendGrid <c>dropped</c>, e.g. a suppressed address): Failed with the reason's slug.</summary>
    Dropped,

    /// <summary>The recipient reported it as spam: an email OptOut (<see cref="EmailOptOutSources.Spam"/>), marketing paused, <c>spamreport</c> code.</summary>
    SpamReport,

    /// <summary>The recipient unsubscribed through the provider: an email OptOut (<see cref="EmailOptOutSources.Unsubscribe"/>), marketing paused.</summary>
    Unsubscribe,

    /// <summary>As <see cref="Unsubscribe"/>, from an unsubscribe group (SendGrid <c>group_unsubscribe</c>).</summary>
    GroupUnsubscribe,
}

/// <summary>The <c>ContactConsent.Source</c> of an email opt-out a provider reported (Plan 4 Task 11, spec 7.4).</summary>
public static class EmailOptOutSources
{
    public const string Unsubscribe = "provider-unsubscribe";
    public const string Spam = "provider-spam";
}

/// <summary>
/// The common email event a provider's callback translator produces (Plan 4 Task 11, spec 7.2: <c>EmailEvent</c>): the provider's message
/// id (SendGrid: the <c>X-Message-Id</c> the send returned, i.e. <c>sg_message_id</c> up to its first dot), our <c>crm.Message</c> id when
/// the event carries it (<c>dp_message_id</c>), what happened, and for a failure a slug code (never provider text). <see cref="EventId"/> is the
/// dedupe key (<see cref="ProviderEventReceipt"/>; SendGrid <c>sg_event_id</c>). Ids only: never the recipient's address.
/// </summary>
public sealed record EmailEvent(ProviderKind Provider, string EventId, string ProviderMessageId, Guid? OurId, EmailEventKind Kind, string? Code)
{
    /// <summary>The connection whose webhook delivered the event (set by the endpoint). An email sent on any other connection is never changed.</summary>
    public Guid? ConnectionId { get; init; }

    /// <summary>
    /// User decision 5: a hard bounce (SendGrid event <c>bounce</c> with type <c>bounce</c>; never <c>blocked</c>, <c>deferred</c> or
    /// <c>dropped</c>), which marks the recipient's email contact points undeliverable (<c>hard-bounce</c>), even after Delivered.
    /// </summary>
    public bool HardBounce { get; init; }

    /// <summary>When the provider says the event happened (SendGrid <c>timestamp</c>, UTC), or null when absent or unreadable.</summary>
    public DateTime? OccurredAt { get; init; }

    /// <summary>The opt-out source this event records, or null when it records none.</summary>
    public string? OptOutSource => Kind switch
    {
        EmailEventKind.SpamReport => EmailOptOutSources.Spam,
        EmailEventKind.Unsubscribe or EmailEventKind.GroupUnsubscribe => EmailOptOutSources.Unsubscribe,
        _ => null,
    };

    /// <summary>The delivery status this event reports (Sent, Delivered or Failed), or null for an opt-out event.</summary>
    public DeliveryStatus? Status => Kind switch
    {
        EmailEventKind.Processed or EmailEventKind.Deferred => DeliveryStatus.Sent,
        EmailEventKind.Delivered => DeliveryStatus.Delivered,
        EmailEventKind.Bounce or EmailEventKind.Blocked or EmailEventKind.Dropped => DeliveryStatus.Failed,
        _ => null,
    };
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
