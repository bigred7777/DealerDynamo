using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>What a provider delivery callback did.</summary>
public enum DeliveryCallbackOutcome
{
    /// <summary>The status was applied (including a late Sent transition).</summary>
    Applied,

    /// <summary>Stored as the pending status of a send whose outcome is not recorded yet.</summary>
    Pending,

    /// <summary>The same callback was processed before (<c>integration.ProviderEventReceipt</c>).</summary>
    Duplicate,

    /// <summary>Matched, but nothing to change (an older status, Failed after Delivered, ...).</summary>
    Unchanged,

    /// <summary>No outbound message or system text of this tenant matches.</summary>
    UnknownMessage,
}

/// <summary>
/// Applies the common delivery event (<see cref="DeliveryStatusChanged"/>, from a provider's callback translator) to the CRM (Plan 4 Task 9,
/// spec 7.1/7.4). One transaction on the routed tenant's context (which must have none open; a deadlock victim is run again). The target:
/// by our id when the callback carries it (a <c>crm.Message</c>, else a <c>crm.SystemSmsRequest</c>), otherwise by the provider's id
/// (<c>Message.ProviderMessageId</c>, then <c>SystemSmsRequest.OutboundProviderMessageId</c>); read with UPDLOCK. A target claimed on another
/// connection than the webhook's is left alone. Then the event's receipt (<see cref="ProviderEventReceipts"/>): a redelivered callback is
/// <see cref="DeliveryCallbackOutcome.Duplicate"/> and changes nothing. A target already settled with another provider id is left alone.
/// <list type="bullet">
/// <item><b>Still Sending, no provider id</b> (the provider answered the callback before our outcome was recorded): the status is stored as
/// pending (<c>PendingProviderStatus</c>, <c>PendingProviderErrorCode</c>, <c>PendingProviderMessageId</c>; a later Delivered or Failed
/// outranks Sent, Failed never replaces Delivered). The outcome (or, after the lease, the reaper, for which the provider id counts as Found)
/// applies it after the Sent transition.</item>
/// <item><b>Sent</b> (or Delivered): <see cref="MessageSender.ApplyProviderStatusAsync"/> / <see cref="SystemSmsSender.ApplyProviderStatusAsync"/>:
/// Delivered over Sent; Failed over Sent with the error code on <c>ProviderFailureCode</c>.</item>
/// <item><b>Failed with no provider id</b> after a claim (the reaper gave up on an unknown outcome, <c>send-outcome-unknown</c>, or a later
/// attempt was refused): the callback proves the provider accepted it. Sent or Delivered → the Sent transition through
/// <see cref="MessageSender.MarkSentAsync"/> / <see cref="SystemSmsSender.MarkSentAsync"/>, so the send is metered exactly once (it never was),
/// then Delivered if reported, plus a timeline note for a message. Never resent. Failed → the provider id and error code are recorded (and
/// for Twilio's opt-out code, the CRM opt-out: fix round 1, M3).</item>
/// <item><b>Queued after a requeue</b> (fix round 1, M1: the reaper's NotFound was wrong): the pending resend is cancelled and the message
/// takes the Sent transition as above, then the reported status.</item>
/// </list>
/// Logs ids, statuses and codes only. Stateless (singleton).
/// </summary>
public sealed partial class DeliveryCallbackService(MessageSender messages, SystemSmsSender systemTexts, TimeProvider time, ILogger<DeliveryCallbackService> logger)
{
    /// <summary>The <c>Activity.Outcome</c> of the timeline note written when a message given up as unknown turns out to have been sent.</summary>
    public const string ConfirmedLateOutcome = "confirmed_sent";

    /// <summary>The <c>Activity.Outcome</c> of the timeline note written when a Delivered email later hard-bounces (user decision 5).</summary>
    public const string BouncedAfterDeliveryOutcome = "bounced_after_delivery";

    public async Task<DeliveryCallbackOutcome> ApplyAsync(PlatformDbContext db, DeliveryStatusChanged e, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(e);
        _ = db.Tenant.TenantId ?? throw new InvalidOperationException("A delivery callback needs a tenant context.");
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("A delivery callback runs in a transaction of its own: use a context with no transaction open.");
        var outcome = await LeadTransaction.RunAsync(db, async token =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            Message? message = null;
            SystemSmsRequest? row = null;
            if (e.OurId is { } id)
            {
                message = await MessageSender.LockAsync(db, id, token);
                if (message is { Direction: not Direction.Outbound })
                    message = null;
                if (message is null)
                    row = await SystemSmsSender.LockAsync(db, id, token);
            }

            if (message is null && row is null)
            {
                message = await db.Set<Message>()
                    .FromSql($"SELECT * FROM crm.Message WITH (UPDLOCK, ROWLOCK) WHERE ProviderMessageId = {e.ProviderMessageId}")
                    .Where(m => m.Direction == Direction.Outbound).FirstOrDefaultAsync(token);
                if (message is null)
                    row = await db.Set<SystemSmsRequest>()
                        .FromSql($"SELECT * FROM crm.SystemSmsRequest WITH (UPDLOCK, ROWLOCK) WHERE OutboundProviderMessageId = {e.ProviderMessageId}")
                        .FirstOrDefaultAsync(token);
            }

            // Another connection's webhook never touches the send, nor uses up the event's receipt.
            if (OtherConnection(message?.ConnectionId ?? row?.ConnectionId, e))
            {
                LogOtherConnection(logger, message?.Id ?? row!.Id);
                return DeliveryCallbackOutcome.Unchanged;
            }

            // The target is locked first, so a concurrent duplicate waits here and then finds the receipt.
            if (!await ProviderEventReceipts.TryRecordAsync(db, e.Provider, e.EventId, now, token))
                return DeliveryCallbackOutcome.Duplicate;
            if (message is not null)
                return await MessageAsync(db, message, e, now, token);
            if (row is not null)
                return await SystemTextAsync(db, row, e, token);
            return DeliveryCallbackOutcome.UnknownMessage;
        }, ct);
        LogApplied(logger, e.Provider, e.OurId, e.Status, e.ErrorCode ?? "-", outcome);
        return outcome;
    }

    /// <summary>
    /// Plan 4 Task 11 (spec 7.4): applies one provider email event (<see cref="EmailEvent"/>, from SendGrid's translator) in a transaction of
    /// its own on the routed tenant's context (which must have none open; a deadlock victim is run again). The same rules as
    /// <see cref="ApplyAsync"/>, generalised rather than duplicated:
    /// <list type="bullet">
    /// <item>The target is an outbound <c>crm.Message</c> only (no system texts by email): by our id (<c>dp_message_id</c>), else by the
    /// provider id, read with UPDLOCK. Stricter than SMS (ruling 3): it must have been claimed on the webhook's own connection; a message
    /// of another connection, of no connection (Logging) or of another tenant (RLS: not found) is never changed and does not use up the
    /// receipt.</item>
    /// <item>Then the receipt (<see cref="ProviderEventReceipts"/>, keyed by <c>sg_event_id</c>): a redelivered event is
    /// <see cref="DeliveryCallbackOutcome.Duplicate"/>.</item>
    /// <item>A status event (processed/deferred → Sent, delivered → Delivered, bounce/blocked/dropped → Failed with its slug) takes exactly the
    /// SMS paths: pending proof while Sending, the status over Sent, the late Sent transition (metered once) of a send the reaper failed or
    /// requeued.</item>
    /// <item><b>A hard bounce</b> (user decision 5, <see cref="EmailEvent.HardBounce"/>) first marks every live email point of the tenant
    /// with the message's To address undeliverable (<see cref="UndeliverableEmails.FlagAsync"/>, reason <c>hard-bounce</c>, the event's time),
    /// then takes the status path (Failed <c>bounce</c>). After Delivered the message stays Delivered and gets a timeline note
    /// (<see cref="BouncedAfterDeliveryOutcome"/>); the address is flagged all the same. A redelivered bounce is a Duplicate (receipt).</item>
    /// <item>An opt-out event (spamreport, unsubscribe, group_unsubscribe): an email OptOut through
    /// <see cref="MessageSender.ProviderEmailOptOutAsync"/> (marketing and automated steps paused); a spam report also stores
    /// <c>spamreport</c> on <c>ProviderFailureCode</c> (complaint accounting). The status is left as it is.</item>
    /// </list>
    /// </summary>
    public async Task<DeliveryCallbackOutcome> ApplyEmailAsync(PlatformDbContext db, EmailEvent e, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(e);
        _ = db.Tenant.TenantId ?? throw new InvalidOperationException("An email event needs a tenant context.");
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("An email event runs in a transaction of its own: use a context with no transaction open.");
        var outcome = await LeadTransaction.RunAsync(db, async token =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            Message? message = null;
            if (e.OurId is { } id)
            {
                message = await MessageSender.LockAsync(db, id, token);
                if (message is { Direction: not Direction.Outbound })
                    message = null;
            }

            message ??= await db.Set<Message>()
                .FromSql($"SELECT * FROM crm.Message WITH (UPDLOCK, ROWLOCK) WHERE ProviderMessageId = {e.ProviderMessageId}")
                .Where(m => m.Direction == Direction.Outbound).FirstOrDefaultAsync(token);

            if (message is not null && e.ConnectionId is { } from && message.ConnectionId != from)
            {
                LogOtherConnection(logger, message.Id);
                return DeliveryCallbackOutcome.Unchanged;
            }

            if (!await ProviderEventReceipts.TryRecordAsync(db, e.Provider, e.EventId, now, token))
                return DeliveryCallbackOutcome.Duplicate;
            if (message is null)
                return DeliveryCallbackOutcome.UnknownMessage;
            // User decision 5: a hard bounce marks the recipient's email points undeliverable, whatever the message's state (also after
            // Delivered, which stays Delivered with a timeline note). Only for the send it matches (same provider id once one is recorded).
            if (e.HardBounce && (message.ProviderMessageId is null || string.Equals(message.ProviderMessageId, e.ProviderMessageId, StringComparison.Ordinal)))
            {
                var at = e.OccurredAt is { } occurred && occurred <= now ? occurred : now;
                var flagged = await UndeliverableEmails.FlagAsync(db, message.ToAddress, UndeliverableEmails.HardBounceReason, at, now, token);
                LogUndeliverable(logger, message.Id, flagged);
                if (message.DeliveryStatus == DeliveryStatus.Delivered)
                {
                    await BouncedAfterDeliveryAsync(db, message, now, token);
                    return DeliveryCallbackOutcome.Applied;
                }
            }

            if (e.Status is { } status)
                return await MessageAsync(db, message, new DeliveryStatusChanged(e.Provider, e.EventId, e.ProviderMessageId, message.Id, status, e.Code)
                {
                    ConnectionId = e.ConnectionId,
                }, now, token, failedIsTerminal: true);
            return await EmailOptOutAsync(db, message, e, token);
        }, ct);
        LogEmailApplied(logger, e.Provider, e.OurId, e.Kind, e.Code ?? "-", outcome);
        return outcome;
    }

    /// <summary>
    /// User decision 5: a hard bounce reported after Delivered. The message stays Delivered (a status never regresses); one system timeline
    /// note (ids only) says the address has since bounced and is marked undeliverable.
    /// </summary>
    private static async Task BouncedAfterDeliveryAsync(PlatformDbContext db, Message message, DateTime now, CancellationToken ct)
    {
        var customerId = await db.Set<Conversation>().AsNoTracking()
            .Where(c => c.Id == message.ConversationId).Select(c => (Guid?)c.CustomerId).SingleOrDefaultAsync(ct);
        if (customerId is null)
            return;
        db.Add(new Activity
        {
            // A system note (no Direction): never counted as contact.
            TenantId = message.TenantId, CustomerId = customerId.Value, LeadId = message.LeadId, Kind = ActivityKind.Note, Direction = null,
            Outcome = BouncedAfterDeliveryOutcome, OccurredAt = now,
            Body = $"Email message {message.Id} was reported delivered, but the address has since hard-bounced: it is marked undeliverable "
                   + $"and further email to it fails ({UndeliverableEmails.SendDeniedReason}).",
        });
    }

    private async Task<DeliveryCallbackOutcome> EmailOptOutAsync(PlatformDbContext db, Message message, EmailEvent e, CancellationToken ct)
    {
        if (message.ProviderMessageId is { } known && !string.Equals(known, e.ProviderMessageId, StringComparison.Ordinal))
        {
            LogOtherProviderId(logger, message.Id);
            return DeliveryCallbackOutcome.Unchanged;
        }

        if (e.OptOutSource is not { } source)
            return DeliveryCallbackOutcome.Unchanged;
        if (e.Kind == EmailEventKind.SpamReport)
            message.ProviderFailureCode = MessageSender.CutCode(e.Code);
        var eventName = e.Kind switch
        {
            EmailEventKind.SpamReport => "spamreport",
            EmailEventKind.GroupUnsubscribe => "group_unsubscribe",
            _ => "unsubscribe",
        };
        return await messages.ProviderEmailOptOutAsync(db, message, source, eventName, ct)
            ? DeliveryCallbackOutcome.Applied
            : DeliveryCallbackOutcome.Unchanged;
    }

    /// <param name="failedIsTerminal">Fix round 1 (M3), email: a pending Failed (a bounce, a drop) is final; a later Delivered never replaces it.
    /// SMS keeps the carrier rule (a Delivered may follow a transient Failed report).</param>
    private async Task<DeliveryCallbackOutcome> MessageAsync(
        PlatformDbContext db, Message message, DeliveryStatusChanged e, DateTime now, CancellationToken ct, bool failedIsTerminal = false)
    {
        if (message.ProviderMessageId is { } known && !string.Equals(known, e.ProviderMessageId, StringComparison.Ordinal))
        {
            LogOtherProviderId(logger, message.Id);
            return DeliveryCallbackOutcome.Unchanged;
        }

        switch (message.DeliveryStatus)
        {
            case DeliveryStatus.Sending when message.ProviderMessageId is null:
                (message.PendingProviderStatus, message.PendingProviderErrorCode) =
                    Merge(message.PendingProviderStatus, message.PendingProviderErrorCode, e.Status, e.ErrorCode, failedIsTerminal);
                message.PendingProviderMessageId = e.ProviderMessageId;
                return DeliveryCallbackOutcome.Pending;
            case DeliveryStatus.Sent or DeliveryStatus.Delivered:
                return await messages.ApplyProviderStatusAsync(db, message, e.Status, e.ErrorCode, ct)
                    ? DeliveryCallbackOutcome.Applied
                    : DeliveryCallbackOutcome.Unchanged;
            case DeliveryStatus.Failed when message.ProviderMessageId is null && message.SendAttempt > 0:
                if (e.Status == DeliveryStatus.Failed)
                {
                    message.ProviderMessageId = e.ProviderMessageId;
                    message.ProviderFailureCode = MessageSender.CutCode(e.ErrorCode) ?? message.ProviderFailureCode;
                    // Fix round 1 (M3): the same opt-out as a failure reported after Sent.
                    await messages.ProviderOptOutIfReportedAsync(db, message, e.ErrorCode, ct);
                    return DeliveryCallbackOutcome.Applied;
                }

                // The provider accepted it after all: the one Sent transition (metered there), never a resend.
                await LateSentAsync(db, message, e, now, "had been marked as not sent", ct);
                return DeliveryCallbackOutcome.Applied;
            case DeliveryStatus.Queued when message.ProviderMessageId is null && message.SendAttempt > 0:
                // Fix round 1 (M1): requeued (the reaper's NotFound) but proven accepted: Sent now, its pending resend cancelled.
                await new SqlJobScheduler(db).CancelAsync(CrmEvents.MessageSendJob, message.Id, ct);
                await LateSentAsync(db, message, e, now, "had been queued to be sent again", ct);
                return DeliveryCallbackOutcome.Applied;
            default:
                return DeliveryCallbackOutcome.Unchanged;
        }
    }

    /// <summary>
    /// The Sent transition of a message a callback proved accepted after it was given up (Failed) or requeued (Queued): through
    /// <see cref="MessageSender.MarkSentAsync"/> (metered once), then the reported Delivered or Failed, plus one timeline note. Never resent.
    /// </summary>
    private async Task LateSentAsync(PlatformDbContext db, Message message, DeliveryStatusChanged e, DateTime now, string what, CancellationToken ct)
    {
        message.DeliveryStatus = DeliveryStatus.Sending;
        message.ProviderFailureCode = null;
        MessageSender.ClearPending(message);
        await messages.MarkSentAsync(db, message, e.ProviderMessageId, now, null, null, ct);
        if (e.Status != DeliveryStatus.Sent)
            await messages.ApplyProviderStatusAsync(db, message, e.Status, e.ErrorCode, ct);
        var conversation = await db.Set<Conversation>().AsNoTracking()
            .Where(c => c.Id == message.ConversationId).Select(c => new { c.CustomerId, c.Channel }).SingleOrDefaultAsync(ct);
        if (conversation is not null)
            db.Add(new Activity
            {
                // A system note (no Direction): never counted as contact.
                TenantId = message.TenantId, CustomerId = conversation.CustomerId, LeadId = message.LeadId, Kind = ActivityKind.Note,
                Direction = null, Outcome = ConfirmedLateOutcome, OccurredAt = now,
                Body = $"{conversation.Channel} message {message.Id} {what}, but the provider has confirmed it was sent (it was not sent again).",
            });
        LogConfirmedLate(logger, message.Id);
    }

    private async Task<DeliveryCallbackOutcome> SystemTextAsync(PlatformDbContext db, SystemSmsRequest row, DeliveryStatusChanged e, CancellationToken ct)
    {
        if (row.OutboundProviderMessageId is { } known && !string.Equals(known, e.ProviderMessageId, StringComparison.Ordinal))
        {
            LogOtherProviderId(logger, row.Id);
            return DeliveryCallbackOutcome.Unchanged;
        }

        if (SystemSmsSender.IsSending(row) && row.OutboundProviderMessageId is null)
        {
            (row.PendingProviderStatus, row.PendingProviderErrorCode) = Merge(row.PendingProviderStatus, row.PendingProviderErrorCode, e.Status, e.ErrorCode);
            row.PendingProviderMessageId = e.ProviderMessageId;
            return DeliveryCallbackOutcome.Pending;
        }

        if (row.SentAt is not null)
            return await systemTexts.ApplyProviderStatusAsync(db, row, e.Status, e.ErrorCode, ct)
                ? DeliveryCallbackOutcome.Applied
                : DeliveryCallbackOutcome.Unchanged;

        if (row.FailedAt is not null && row.OutboundProviderMessageId is null && row.SendingStartedAt is { } started)
        {
            if (e.Status == DeliveryStatus.Failed)
            {
                row.OutboundProviderMessageId = e.ProviderMessageId;
                row.ProviderFailureCode = MessageSender.CutCode(e.ErrorCode) ?? "failed";
                return DeliveryCallbackOutcome.Applied;
            }

            // Given up as unknown, but accepted: Sent (metered once), never resent.
            row.FailedAt = null;
            row.FailureReason = null;
            await systemTexts.MarkSentAsync(db, row, e.ProviderMessageId, started, null, ct);
            LogConfirmedLate(logger, row.Id);
            return DeliveryCallbackOutcome.Applied;
        }

        return DeliveryCallbackOutcome.Unchanged;
    }

    /// <summary>The send was claimed on a connection other than the one whose webhook delivered the event.</summary>
    private static bool OtherConnection(Guid? claimedOn, DeliveryStatusChanged e) =>
        e.ConnectionId is { } from && claimedOn is { } on && on != from;

    /// <summary>
    /// Two reports for one send: Delivered and Failed outrank Sent; Failed never replaces Delivered; Delivered replaces Failed only when
    /// <paramref name="failedIsTerminal"/> is false (SMS; for email a bounce or drop is final, fix round 1 M3).
    /// </summary>
    private static (DeliveryStatus, string?) Merge(
        DeliveryStatus? current, string? currentCode, DeliveryStatus incoming, string? incomingCode, bool failedIsTerminal = false) =>
        (current, incoming) switch
        {
            (null, _) or (DeliveryStatus.Sent, _) => (incoming, incoming == DeliveryStatus.Failed ? incomingCode : null),
            (DeliveryStatus.Failed, DeliveryStatus.Delivered) when !failedIsTerminal => (DeliveryStatus.Delivered, null),
            _ => (current.Value, currentCode),
        };

    [LoggerMessage(Level = LogLevel.Information, Message = "{Provider} delivery callback (ours {OurId}): {Status} ({Code}) → {Outcome}.")]
    private static partial void LogApplied(ILogger logger, Data.Integration.ProviderKind provider, Guid? ourId, DeliveryStatus status, string code, DeliveryCallbackOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Provider} email event (ours {OurId}): {Kind} ({Code}) → {Outcome}.")]
    private static partial void LogEmailApplied(ILogger logger, Data.Integration.ProviderKind provider, Guid? ourId, EmailEventKind kind, string code, DeliveryCallbackOutcome outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Hard bounce for message {MessageId}: {Count} email contact point(s) newly marked undeliverable (hard-bounce).")]
    private static partial void LogUndeliverable(ILogger logger, Guid messageId, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery callback for {Id} came from another connection's webhook than the one it was sent on; ignored.")]
    private static partial void LogOtherConnection(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Delivery callback for {Id} carries another provider id than the one recorded; ignored.")]
    private static partial void LogOtherProviderId(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Id} had been given up as not sent; the provider's callback confirms it was sent (Sent now, not resent).")]
    private static partial void LogConfirmedLate(ILogger logger, Guid id);
}
