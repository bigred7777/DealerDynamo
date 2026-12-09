using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// One ordinary inbound message (not an opt-out, opt-in or HELP), as handled by <see cref="InboundMessageService"/> and, for an unknown
/// or ambiguous sender, stored as the raw payload of its lead (<c>crm.LeadRawPayload.Payload</c>, web JSON, Plan 5 Task 5), so a lead
/// held while the dealer is suspended still carries the message when it is released. Personal data: prints nothing but the provider id.
/// </summary>
internal sealed record InboundPayload(ContactChannel Channel, string From, string? To, string? Subject, string Body, string ProviderMessageId)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Channel = ").Append(Channel).Append(", ProviderMessageId = ").Append(ProviderMessageId);
        return true;
    }
}

/// <summary>
/// Plan 5 Task 5: what the account status changes for an ordinary inbound message, all in this file. Opt-outs, opt-ins, HELP and
/// delivery receipts are not affected (they are handled before <c>AppendAsync</c> calls <see cref="KeepWhileInactiveAsync"/>).
/// </summary>
public sealed partial class InboundMessageService
{
    /// <summary><c>LeadRawPayload.Source</c> of an inbound text's lead.</summary>
    public const string InboundSmsIntakeSource = "inbound-sms";

    /// <summary><c>LeadRawPayload.Source</c> of an inbound email's lead.</summary>
    public const string InboundEmailIntakeSource = "inbound-email";

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>
    /// An ordinary message while the dealer is not active (the status read under the tenant-row lock):
    /// <list type="bullet">
    /// <item><b>Suspended</b>, sender matched to exactly one customer: the message goes into that customer's conversation and nothing else
    /// happens (no <c>crm.message.received</c>, so no notification; no enrollment stop; no possible revocation raised to staff; no
    /// auto-reply). Nothing is needed on reactivation: it is already in the conversation.</item>
    /// <item><b>Suspended</b>, sender unmatched or ambiguous: the message is stored as a <c>Held</c> raw lead
    /// (<see cref="IntakeOptions.InboundMessage"/>), its raw payload being the message itself. No customer, conversation or message yet:
    /// <see cref="ProcessReleasedAsync"/> makes them when the release job lets the lead go. A resend of the same provider message finds
    /// the held row by its dedupe key (<c>sms:{id}</c> / <c>email:{id}</c>) and is <see cref="InboundOutcome.Duplicate"/>.</item>
    /// <item><b>Closed</b>: nothing is stored (<see cref="InboundOutcome.Dropped"/>).</item>
    /// </list>
    /// </summary>
    private async Task<InboundResult> KeepWhileInactiveAsync(
        PlatformDbContext db, InboundPayload message, Guid rooftopId, TenantStatus status, DateTime now, CancellationToken ct)
    {
        if (status != TenantStatus.Suspended)
            return new InboundResult(InboundOutcome.Dropped);

        var match = await CustomerMatcher.MatchContactPointAsync(db, message.Channel, message.From, ct);
        if (match.CustomerId is { } matched)
            return await DeliverAsync(db, matched, message, rooftopId, Detection.None, now, now, notify: false, InboundOutcome.HeldQuietly, ct);

        var accepted = await intake.AcceptAsync(db, LeadInput(message, rooftopId), IntakeOptions.InboundMessage, ct);
        if (accepted.TenantClosed)
            return new InboundResult(InboundOutcome.Dropped); // not reachable: the status is locked above
        return new InboundResult(accepted.AlreadyReceived ? InboundOutcome.Duplicate : InboundOutcome.HeldQuietly);
    }

    /// <summary>
    /// Called by the <c>crm-leads</c> consumer (<see cref="Handlers.LeadReceivedHandler"/>) for every lead it would process, inside its
    /// transaction, after its account-status check. False when the lead is not an inbound message's (the consumer processes it as usual).
    /// True when it is: the held message is handled now as an active dealer's ordinary message would have been, only later. The raw row
    /// is locked first (the processor's lock order); then, by the sender's match now:
    /// <list type="bullet">
    /// <item>Unmatched or ambiguous: the lead is processed (a lead arriving late, with the usual new-lead handling; an ambiguous sender's
    /// new customer flagged <c>PossibleDuplicate</c>).</item>
    /// <item>Matched to exactly one customer (an earlier held message from the same sender was released first and made the customer):
    /// no second lead; the raw row is marked <c>Processed</c> without one, and the message is appended to that customer, as the second
    /// text of an active dealer's new contact is.</item>
    /// </list>
    /// Then the message is delivered into that customer's conversation, sent at the time it was received, with <c>crm.message.received</c>,
    /// the enrollment stop and a possible revocation for a Tier 3 phrase. Exactly once: a row already <c>Processed</c> (a redelivery,
    /// a reconciler's re-enqueue) is done (its message was delivered in the transaction that processed it), and the message is only
    /// added if no inbound message with its provider id exists.
    /// </summary>
    internal async Task<bool> ProcessReleasedAsync(PlatformDbContext db, LeadReceived lead, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(lead);
        var raw = (await db.Database.SqlQuery<ReleasedRaw>($"""
                SELECT ProcessingStatus, Source, Payload, ReceivedAt
                FROM crm.LeadRawPayload WITH (UPDLOCK, ROWLOCK)
                WHERE Id = {lead.RawPayloadId} AND IsDeleted = 0
                """).ToListAsync(ct)).SingleOrDefault();
        if (raw is null || raw.Source is not (InboundSmsIntakeSource or InboundEmailIntakeSource) || ReadPayload(raw.Payload) is not { } message)
            return false;
        switch (Enum.Parse<LeadRawPayloadStatus>(raw.ProcessingStatus))
        {
            case LeadRawPayloadStatus.Processed:
                return true;
            case LeadRawPayloadStatus.Rejected:
                return false; // the processor refuses it, as for any rejected payload
        }

        var now = time.GetUtcNow().UtcDateTime;
        var match = await CustomerMatcher.MatchContactPointAsync(db, message.Channel, message.From, ct);
        Guid customerId;
        InboundOutcome outcome;
        if (match.CustomerId is { } matched)
        {
            var processed = LeadRawPayloadStatus.Processed;
            var actor = db.Tenant.UserId;
            await db.Set<LeadRawPayload>().Where(r => r.Id == lead.RawPayloadId && r.ProcessingStatus != processed)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Processed)
                    .SetProperty(r => r.UpdatedAt, now)
                    .SetProperty(r => r.UpdatedBy, actor), ct);
            (customerId, outcome) = (matched, InboundOutcome.Appended);
        }
        else
        {
            (customerId, _) = await ProcessLeadAsync(db, lead, match.Ambiguous, now, ct);
            outcome = InboundOutcome.LeadCreated;
        }

        if (await db.Set<Message>().IgnoreQueryFilters().AnyAsync(m => m.ProviderMessageId == message.ProviderMessageId && m.Direction == Direction.Inbound, ct))
            return true;
        var detection = message.Channel == ContactChannel.Sms
            ? OptOutDetector.DetectSms(message.Body,
                await db.Set<Message>().AnyAsync(m => m.Direction == Direction.Inbound && m.FromAddress == message.From, ct))
            : OptOutDetector.DetectEmail(message.Subject, message.Body);
        // Opt-outs were handled when it arrived; only a possible revocation can still come of it.
        if (!detection.IsFlag)
            detection = Detection.None;
        var result = await DeliverAsync(db, customerId, message, lead.RooftopId, detection, DateTime.SpecifyKind(raw.ReceivedAt, DateTimeKind.Utc), now,
            notify: true, outcome, ct);
        LogHandled(logger, message.Channel, result.Outcome, detection.Rule ?? "none", result.MessageId, result.CustomerId, result.RevocationId);
        return true;
    }

    /// <summary>The intake input of an unknown or ambiguous sender's lead: the message as the raw payload, a minimal parsed lead.</summary>
    private static IntakeInput LeadInput(InboundPayload message, Guid rooftopId)
    {
        var sms = message.Channel == ContactChannel.Sms;
        var providerLeadId = (sms ? "sms:" : "email:") + message.ProviderMessageId;
        var lead = new LeadReceived(
            LeadReceived.CurrentVersion, Guid.Empty, rooftopId, sms ? InboundSmsSource : InboundEmailSource,
            sms ? LeadSourceCategory.Phone : LeadSourceCategory.Internet, LeadType.Sales, providerLeadId,
            new LeadPerson(null, null, sms ? null : message.From, sms ? message.From : null, null), null, null, null, null, null);
        return new IntakeInput(rooftopId, sms ? "sms" : "email", sms ? InboundSmsIntakeSource : InboundEmailIntakeSource,
            JsonSerializer.SerializeToUtf8Bytes(message, PayloadJson), lead, null, providerLeadId);
    }

    /// <summary>The stored message, or null for a payload that is not one (a row written before Plan 5 Task 5 held the parsed lead).</summary>
    private static InboundPayload? ReadPayload(string stored)
    {
        try
        {
            return JsonSerializer.Deserialize<InboundPayload>(LeadIntake.DecodePayload(stored), PayloadJson) is
                { From: not null, ProviderMessageId: not null, Body: not null } message
                ? message
                : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private sealed record ReleasedRaw(string ProcessingStatus, string Source, string Payload, DateTime ReceivedAt);
}
