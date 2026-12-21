using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging;

/// <summary>An inbound SMS as the provider webhook delivers it. Personal data: prints nothing but the provider id.</summary>
public sealed record InboundSms(string? From, string? To, string? Body, string? ProviderMessageId)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("ProviderMessageId = ").Append(ProviderMessageId);
        return true;
    }
}

public enum InboundOutcome { Appended, LeadCreated, OptedOut, OptedIn, Help, Duplicate, HeldQuietly, Dropped }

/// <summary>What an inbound message did. <see cref="RevocationId"/>: the Tier 3 flag it raised, if any.</summary>
public sealed record InboundResult(InboundOutcome Outcome, Guid? MessageId = null, Guid? CustomerId = null, Guid? RevocationId = null);

/// <summary>
/// An inbound message that can never be handled as sent (no usable sender or message id): a deterministic failure. The webhook stores it
/// in <c>crm.InboundFailure</c> with <see cref="Reason"/> and answers 202 (never 503, which would make the sender retry forever).
/// </summary>
public sealed class InboundMessageRejectedException(string reason)
    : Exception($"The inbound message was rejected: {reason}.")
{
    /// <summary>A fixed reason code (never input text).</summary>
    public string Reason { get; } = reason;
}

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

public enum DeliveryUpdate { Updated, Unchanged, UnknownMessage, IgnoredStatus }

/// <summary>
/// Inbound SMS and email replies (Plan 3 Task 12; user decisions U4/U5, ruling R35). Stateless (singleton): every call works on a context
/// of the routed tenant (the webhook's), in ONE transaction run by <see cref="LeadTransaction.RunAsync{T}"/> (a deadlock victim is redone
/// from scratch). Writes only <c>crm.*</c>, the outbox and scheduled jobs. Logs ids, outcomes and rule slugs only: never a body, number,
/// address or subject.
/// <para>
/// <b>SMS</b> (<see cref="HandleSmsAsync"/>): the body is classified by <see cref="OptOutDetector"/> BEFORE the sender is matched, so an
/// unknown sender's STOP still opts out.
/// <list type="bullet">
/// <item><b>Tier 1/2 opt-out</b>: an <c>OptOut</c> row for the number at once (U5: blocks every SMS purpose for the tenant, never email;
/// queued messages die at the send-time re-check), Source <c>sms-keyword</c> or <c>sms-phrase</c>, EvidenceRef <c>sms:{providerMessageId}</c>,
/// CustomerId only when exactly one customer has the number. Any Open flag for the number is Confirmed. Only when the number was not already
/// opted out: one confirmation text (<c>crm.sms.system_reply</c>, consent bypassed). Automated cadence steps of the matched customer stop.
/// The message itself is not appended to a conversation.</item>
/// <item><b>Re-opt-in</b> (<c>start</c>, <c>unstop</c>, <c>yes</c>) when the number is opted out or has no consent: an <c>OptIn</c> with
/// <c>ConsentBasis.InboundInitiated</c> (restores Transactional and Conversational texts only, R32) and any Open flag is Dismissed. When the
/// number is already opted in no consent row is written (a later inbound-initiated row would otherwise outrank a written opt-in and stop
/// automated texts), but START/UNSTOP still dismiss the Open flag (fix round 1, I1/R36); <c>yes</c> is then an ordinary reply.</item>
/// <item><b>HELP</b>: the canned reply (rooftop name and number) via <c>crm.sms.system_reply</c>, recorded in <c>crm.SystemSmsRequest</c>
/// (unique per inbound provider message, so a resent HELP replies once).</item>
/// <item><b>Otherwise</b> (Tier 3 or none) the message is appended (see <see cref="AppendAsync"/>), and a Tier 3 hit also raises a
/// possible revocation (<see cref="RevocationService.FlagAsync"/>).</item>
/// </list>
/// </para>
/// <para>
/// <b>Email</b> (<see cref="HandleEmailAsync"/>): the same flow by address, on the text body (HTML already converted). A Tier 1 keyword in
/// the subject or first non-quoted line writes an email <c>OptOut</c> (no confirmation email; SMS consent untouched); a Tier 2 phrase in the
/// non-quoted body only flags. There are no email re-opt-in or HELP keywords.
/// </para>
/// <para>
/// <b>Idempotent</b> on the provider's message id (SMS id or email Message-Id): a resend whose inbound message or consent row already exists
/// is <see cref="InboundOutcome.Duplicate"/> and writes nothing. Consent changes of one point are serialised
/// (<see cref="RevocationService.LockPointAsync"/>), so two concurrent STOPs send one confirmation.
/// </para>
/// <para>
/// <b>Account status</b> (Plan 5 Task 5). Each transaction first reads the tenant's status under the shared tenant-row lock that lead
/// intake, the <c>crm-leads</c> consumer and the release job take (<see cref="LeadIntake.TenantStatusLockedAsync"/>), so a status
/// change waits for an inbound message in progress. Opt-outs, opt-ins and HELP are handled as above in every state (the confirmation
/// and the HELP reply are system texts, which the sending gate lets through). Only an ordinary message changes, in one place:
/// <c>KeepWhileInactiveAsync</c> (InboundMessageService.InactiveDealer.cs): Suspended → kept quietly (<see cref="InboundOutcome.HeldQuietly"/>:
/// no real-time staff notification, no lead for a known customer, no automatic reply, but the enrollment stop and possible-revocation
/// flag still happen), Closed → dropped (<see cref="InboundOutcome.Dropped"/>). Delivery receipts are never affected.
/// </para>
/// </summary>
public sealed partial class InboundMessageService(
    CustomerService customers, LeadIntake intake, LeadProcessor processor, RevocationService revocations, IEnrollmentStopper stopper,
    TimeProvider time, ILogger<InboundMessageService> logger)
{
    public const string InboundSmsSource = "Inbound SMS";
    public const string InboundEmailSource = "Inbound Email";
    public const string SmsKeywordSource = "sms-keyword";
    public const string SmsPhraseSource = "sms-phrase";
    public const string EmailKeywordSource = "email-keyword";

    /// <summary><see cref="Activity.Outcome"/> of the timeline note written for a matched customer's inbound opt-out.</summary>
    public const string OptOutNoteOutcome = "opted_out";

    /// <summary><c>LeadRawPayload.Source</c> of an inbound text's lead.</summary>
    public const string InboundSmsIntakeSource = "inbound-sms";

    /// <summary><c>LeadRawPayload.Source</c> of an inbound email's lead.</summary>
    public const string InboundEmailIntakeSource = "inbound-email";

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public const int MaxProviderIdLength = 200;
    public const int MaxSubjectLength = 200;

    /// <summary>Handles an inbound SMS routed to <paramref name="rooftopId"/> (the <c>to</c> number's rooftop). See the type remarks.</summary>
    /// <exception cref="InboundMessageRejectedException">The sender is not a phone number, or there is no provider message id.</exception>
    public Task<InboundResult> HandleSmsAsync(PlatformDbContext db, Guid rooftopId, InboundSms sms, CancellationToken ct) =>
        HandleSmsCoreAsync(db, rooftopId, sms, null, ct);

    /// <summary>
    /// Plan 4 Task 9 (spec 7.2): the common inbound event from a provider's callback translator (Twilio). The same handling as
    /// <see cref="HandleSmsAsync(PlatformDbContext, Guid, InboundSms, CancellationToken)"/>, plus the event's receipt
    /// (<see cref="ProviderEventReceipts"/>) in the same transaction: a redelivered callback is <see cref="InboundOutcome.Duplicate"/>.
    /// </summary>
    /// <exception cref="InboundMessageRejectedException">The sender is not a phone number, or there is no provider message id.</exception>
    public Task<InboundResult> HandleSmsAsync(PlatformDbContext db, Guid rooftopId, InboundSmsReceived received, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(received);
        return HandleSmsCoreAsync(db, rooftopId, received.Sms, received, ct);
    }

    private async Task<InboundResult> HandleSmsCoreAsync(PlatformDbContext db, Guid rooftopId, InboundSms sms, InboundSmsReceived? receipt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(sms);
        var from = ContactPoints.NormalizePhone(sms.From ?? "") ?? throw new InboundMessageRejectedException("invalid-sender");
        var to = ContactPoints.NormalizePhone(sms.To ?? "") ?? sms.To;
        var providerId = ProviderId(sms.ProviderMessageId) ?? throw new InboundMessageRejectedException("missing-message-id");
        var body = sms.Body ?? "";
        var evidence = "sms:" + providerId;
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Inbound messages need a tenant context.");

        var (result, rule) = await LeadTransaction.RunAsync(db, async token =>
        {
            // First, before any other lock (the order of lead intake): the account status, locked shared until commit.
            var status = await LeadIntake.TenantStatusLockedAsync(db, tenantId, token);
            if (receipt is not null && !await ProviderEventReceipts.TryRecordAsync(db, receipt.Provider, receipt.EventId, time.GetUtcNow().UtcDateTime, token))
                return Done(new InboundResult(InboundOutcome.Duplicate), null);
            if (await AlreadyHandledAsync(db, providerId, ContactChannel.Sms, from, evidence, token))
                return Done(new InboundResult(InboundOutcome.Duplicate), null);

            var earlier = await db.Set<Message>().AnyAsync(m => m.Direction == Direction.Inbound && m.FromAddress == from, token);
            var detection = OptOutDetector.DetectSms(body, earlier);
            var now = time.GetUtcNow().UtcDateTime;
            switch (detection.Intent)
            {
                case InboundIntent.OptOut:
                    return Done(await OptOutAsync(db, ContactChannel.Sms, from, detection.Tier == RevocationTier.Tier1 ? SmsKeywordSource : SmsPhraseSource,
                        evidence, rooftopId, now, token), detection.Rule);
                case InboundIntent.Help:
                    // R36 M2: the reply's recipient lives in crm.SystemSmsRequest (one row per inbound provider message), the event
                    // carries its id. A concurrent resend of the same HELP loses the unique index and sends nothing.
                    var requestRowId = Guid.NewGuid();
                    if (!await InsertSystemSmsRequestAsync(db, requestRowId, rooftopId, from, SystemSmsKinds.Help, providerId, now, token))
                        return Done(new InboundResult(InboundOutcome.Duplicate), detection.Rule);
                    db.Outbox.Enqueue(CrmEvents.SystemSmsRequested,
                        new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.Help, rooftopId, SystemSmsRequestId: requestRowId), rooftopId);
                    return Done(new InboundResult(InboundOutcome.Help), detection.Rule);
                case InboundIntent.OptIn:
                    await RevocationService.LockPointAsync(db, ContactChannel.Sms, from, token);
                    if (await LatestAsync(db, ContactChannel.Sms, from, token) is not { Status: ConsentStatus.OptIn })
                    {
                        var match = await CustomerMatcher.MatchContactPointAsync(db, ContactChannel.Sms, from, token);
                        customers.RecordPointConsent(db, match.CustomerId, ContactChannel.Sms, from, ConsentStatus.OptIn, ConsentBasis.InboundInitiated,
                            SmsKeywordSource, evidence, ConsentCapturedBy.Dealer);
                        await revocations.CloseOpenAsync(db, ContactChannel.Sms, from, PossibleRevocationStatus.Dismissed, null,
                            RevocationService.OptedInReason, now, token);
                        return Done(new InboundResult(InboundOutcome.OptedIn, CustomerId: match.CustomerId), detection.Rule);
                    }

                    // Already opted in (R36): START/UNSTOP write no consent row (a newer inbound-initiated row would outrank a written
                    // opt-in), but they are still an explicit "keep texting me", so the point's Open flag is dismissed and its job
                    // cancelled (I1). "yes" is an ordinary reply and dismisses nothing.
                    if (OptOutDetector.Normalize(body) != "yes")
                    {
                        await revocations.CloseOpenAsync(db, ContactChannel.Sms, from, PossibleRevocationStatus.Dismissed, null,
                            RevocationService.OptedInReason, now, token);
                        return Done(new InboundResult(InboundOutcome.OptedIn), detection.Rule);
                    }

                    detection = Detection.None;
                    break;
            }

            return Done(await AppendAsync(db, new InboundPayload(ContactChannel.Sms, from, to, null, body, providerId), rooftopId, detection, status, now, token),
                detection.Rule);
        }, ct);
        return Logged(result, ContactChannel.Sms, rule);
    }

    /// <summary>
    /// Handles an email to a <c>crm</c> inbound address (<paramref name="toAddress"/>, routed to <paramref name="rooftopId"/>). See the type
    /// remarks.
    /// </summary>
    /// <exception cref="InboundMessageRejectedException">There is no usable From address.</exception>
    public async Task<InboundResult> HandleEmailAsync(PlatformDbContext db, Guid rooftopId, string toAddress, InboundEmail email, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(email);
        var from = ContactPoints.NormalizeEmail(email.From ?? "") ?? throw new InboundMessageRejectedException("invalid-sender");
        // Without a Message-Id the email cannot be recognised when resent; it still gets a unique id.
        var providerId = ProviderId(email.MessageId) ?? "no-message-id:" + Guid.NewGuid().ToString("N");
        var evidence = "email:" + providerId;
        var subject = email.Subject?.Trim() is { Length: > 0 } s ? (s.Length > MaxSubjectLength ? s[..MaxSubjectLength] : s) : null;
        var body = email.TextBody ?? "";
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Inbound messages need a tenant context.");

        var (result, rule) = await LeadTransaction.RunAsync(db, async token =>
        {
            // First, before any other lock (the order of lead intake): the account status, locked shared until commit.
            var status = await LeadIntake.TenantStatusLockedAsync(db, tenantId, token);
            if (await AlreadyHandledAsync(db, providerId, ContactChannel.Email, from, evidence, token))
                return Done(new InboundResult(InboundOutcome.Duplicate), null);
            var detection = OptOutDetector.DetectEmail(email.Subject, body);
            var now = time.GetUtcNow().UtcDateTime;
            if (detection.Intent == InboundIntent.OptOut)
                return Done(await OptOutAsync(db, ContactChannel.Email, from, EmailKeywordSource, evidence, rooftopId, now, token), detection.Rule);
            return Done(await AppendAsync(db, new InboundPayload(ContactChannel.Email, from, toAddress, subject, body, providerId), rooftopId, detection,
                status, now, token), detection.Rule);
        }, ct);
        return Logged(result, ContactChannel.Email, rule);
    }

    /// <summary>
    /// A delivery receipt for an outbound message (<c>POST /webhooks/sms/status</c>): <c>delivered</c> → <c>Delivered</c>; <c>failed</c> or
    /// <c>undelivered</c> → <c>Failed</c> (never over <c>Delivered</c>); any other status is ignored. Looked up by <c>ProviderMessageId</c>
    /// among the tenant's outbound messages sent with no provider connection (T4: never a real provider's message).
    /// </summary>
    public static async Task<DeliveryUpdate> UpdateDeliveryStatusAsync(PlatformDbContext db, string? providerMessageId, string? status, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        DeliveryStatus? target = status?.Trim().ToLowerInvariant() switch
        {
            "delivered" => DeliveryStatus.Delivered,
            "failed" or "undelivered" => DeliveryStatus.Failed,
            _ => null,
        };
        var id = ProviderId(providerMessageId);
        if (target is not { } to)
            return DeliveryUpdate.IgnoredStatus;
        if (id is null)
            return DeliveryUpdate.UnknownMessage;

        // Final fix wave (T4): the legacy route is unsigned and connection-less: it only ever touches messages sent with no provider
        // connection (the logging provider). A real provider's message is updated only through its signed, route-keyed webhook.
        var messages = db.Set<Message>().Where(m => m.ProviderMessageId == id && m.Direction == Direction.Outbound && m.ConnectionId == null);
        if (!await messages.AnyAsync(ct))
            return DeliveryUpdate.UnknownMessage;
        var updated = await messages
            .Where(m => m.DeliveryStatus != to && !(to == DeliveryStatus.Failed && m.DeliveryStatus == DeliveryStatus.Delivered))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.DeliveryStatus, to).SetProperty(m => m.UpdatedAt, DateTime.UtcNow), ct);
        return updated > 0 ? DeliveryUpdate.Updated : DeliveryUpdate.Unchanged;
    }

    // ------------------------------------------------------------------ steps

    private async Task<InboundResult> OptOutAsync(
        PlatformDbContext db, ContactChannel channel, string point, string source, string evidence, Guid rooftopId, DateTime now, CancellationToken ct)
    {
        await RevocationService.LockPointAsync(db, channel, point, ct);
        var wasOptedOut = await LatestAsync(db, channel, point, ct) is { Status: ConsentStatus.OptOut };
        var match = await CustomerMatcher.MatchContactPointAsync(db, channel, point, ct);
        var optOut = customers.RecordPointConsent(db, match.CustomerId, channel, point, ConsentStatus.OptOut, ConsentBasis.InboundInitiated, source, evidence,
            ConsentCapturedBy.Dealer);
        await revocations.CloseOpenAsync(db, channel, point, PossibleRevocationStatus.Confirmed, null, null, now, ct);

        // U4: one confirmation, only on a transition into opt-out, and only for SMS. R36 M2: the event names the OptOut row, whose
        // ContactPoint is the recipient (no number in the payload).
        var confirm = channel == ContactChannel.Sms && !wasOptedOut;
        if (confirm)
            db.Outbox.Enqueue(CrmEvents.SystemSmsRequested,
                new SystemSmsRequestedEvent(Guid.NewGuid(), SystemSmsKinds.OptOutConfirmation, rooftopId, ConsentId: optOut.Id), rooftopId);

        if (match.CustomerId is { } customerId)
        {
            await stopper.StopForCustomerAsync(db, customerId, EnrollmentStopReasons.OptedOut, autoOnly: true, ct);
            db.Add(new Activity
            {
                // A system note (no Direction): never counted as contact.
                TenantId = db.Tenant.TenantId!.Value, CustomerId = customerId, Kind = ActivityKind.Note, Direction = null, Outcome = OptOutNoteOutcome,
                Body = $"The customer opted out of {channel} ({source}).{(confirm ? " A confirmation text was sent." : "")}", OccurredAt = now,
            });
        }

        return new InboundResult(InboundOutcome.OptedOut, CustomerId: match.CustomerId);
    }

    /// <summary>
    /// Appends an inbound message. The sender matched to exactly one customer (<see cref="CustomerMatcher.MatchContactPointAsync"/>) → that
    /// customer. Unmatched or ambiguous → lead processing (<see cref="CreateLeadAsync"/>) with source "Inbound SMS" (category Phone) or
    /// "Inbound Email" (category Internet); an ambiguous number's new customer is flagged <c>PossibleDuplicate</c> (Review Focus 1). Then
    /// the message is delivered (<see cref="DeliverAsync"/>). A tenant that is not active never gets here past the first line
    /// (<c>KeepWhileInactiveAsync</c>).
    /// </summary>
    private async Task<InboundResult> AppendAsync(
        PlatformDbContext db, InboundPayload message, Guid rooftopId, Detection detection, TenantStatus status, DateTime now, CancellationToken ct)
    {
        if (!TenantAvailability.IsActive(status))
            return await KeepWhileInactiveAsync(db, message, rooftopId, detection, status, now, ct);

        var match = await CustomerMatcher.MatchContactPointAsync(db, message.Channel, message.From, ct);
        if (match.CustomerId is { } matched)
            return await DeliverAsync(db, matched, message, rooftopId, detection, now, now, notifyStaff: true, InboundOutcome.Appended, ct);

        // Null: this provider message's lead was held while the dealer was suspended and is not processed yet; its message is attached
        // when it is (ProcessReleasedAsync), so this resend adds nothing.
        if (await CreateLeadAsync(db, message, rooftopId, match.Ambiguous, now, ct) is not { } customerId)
            return new InboundResult(InboundOutcome.Duplicate);
        return await DeliverAsync(db, customerId, message, rooftopId, detection, now, now, notifyStaff: true, InboundOutcome.LeadCreated, ct);
    }

    /// <summary>
    /// Puts the message into the customer's conversation at the rooftop (get-or-create, unique), sent at <paramref name="sentAt"/>; then
    /// automated cadence steps stop (Task 13 hook) and a Tier 3 hit raises a possible revocation (detected at <paramref name="now"/>), in
    /// every state (consent rules do not depend on the account status). With <paramref name="notifyStaff"/>, staff are told in real time:
    /// <c>crm.message.received</c> and <c>crm.revocation.flagged</c> are enqueued. Without (a Suspended dealer, Plan 5 Task 5 ruling), neither
    /// is: the message is in the conversation and the flag in the review list when the dealer is reactivated.
    /// </summary>
    private async Task<InboundResult> DeliverAsync(
        PlatformDbContext db, Guid customerId, InboundPayload message, Guid rooftopId, Detection detection, DateTime sentAt, DateTime now, bool notifyStaff,
        InboundOutcome outcome, CancellationToken ct)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Inbound messages need a tenant context.");
        // CRM daily work Task 5: whose reply it is, read BEFORE this method writes the conversation and the message. The rule does not read
        // the message being delivered, and reading other customers' rows while holding this message's locks could deadlock with a
        // concurrent inbound message (without read-committed snapshot, two such transactions each wait for the other's new rows). This
        // removes that wait for a known sender only: for an unknown sender this transaction has already written the customer, the lead
        // and its outbox rows (CreateLeadAsync) before this read, so two such messages at one store can still wait on each other. A
        // deadlock victim is retried by the lead transaction, and read-committed snapshot (on by default on Azure SQL Database) avoids it.
        Guid? owner = notifyStaff ? await ReplyWaiting.OwnerAsync(db, customerId, rooftopId, ct) : null;
        var to = message.To;
        var conversationId = await Conversations.GetOrCreateAsync(db, customerId, message.Channel, rooftopId, message.Subject, now, ct);
        await Conversations.TouchAsync(db, conversationId, sentAt, ct);
        var row = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Inbound, FromAddress = message.From,
            ToAddress = to is { Length: > 320 } ? to[..320] : to, Subject = message.Subject, Body = message.Body, ProviderMessageId = message.ProviderMessageId,
            DeliveryStatus = DeliveryStatus.Received, SentAt = sentAt,
        };
        db.Add(row);
        // The flag below references the message by FK; saved now (inside the transaction).
        await db.SaveChangesAsync(ct);

        await stopper.StopForCustomerAsync(db, customerId, EnrollmentStopReasons.CustomerReplied, autoOnly: true, ct);
        if (notifyStaff)
            EnqueueReceived(db, row.Id, customerId, rooftopId, owner);

        Guid? revocationId = null;
        if (detection.IsFlag)
            revocationId = await revocations.FlagAsync(db, message.Channel, message.From, customerId, row.Id, rooftopId,
                // R38: an unmapped rule escalates rather than auto-converts (every rule is mapped today; a test asserts it).
                detection.Trigger ?? PossibleRevocationTrigger.Word, now, ct, notifyStaff);
        return new InboundResult(outcome, row.Id, customerId, revocationId);
    }

    /// <summary>
    /// <c>crm.message.received</c> (ids only), addressed to whose reply it is (<paramref name="owner"/>, from
    /// <see cref="ReplyWaiting.OwnerAsync"/>, CRM daily work Task 5): the newest open lead's assignee at the rooftop, or nobody when it has
    /// none; with no open lead there, the person who last wrote to the customer from the rooftop; else nobody. The realtime layer tells that
    /// person; every user of the dealership gets the plain notice.
    /// </summary>
    private static void EnqueueReceived(PlatformDbContext db, Guid messageId, Guid customerId, Guid rooftopId, Guid? owner) =>
        db.Outbox.Enqueue(CrmEvents.MessageReceived, new MessageReceivedEvent(messageId, customerId, rooftopId, owner), rooftopId);

    /// <summary>
    /// The lead of an unknown or ambiguous sender (Plan 3 Task 12): stored through <see cref="LeadIntake"/> (<see cref="IntakeOptions.InboundMessage"/>,
    /// ProviderLeadId <c>sms:{id}</c> / <c>email:{id}</c>) and processed in this transaction, as manual entry is. Returns its customer, or
    /// null when the same provider message already has a raw lead that is not processed yet (held while suspended, or released and not yet
    /// consumed: its message is attached then) or that was released into a matched customer's conversation without a lead.
    /// </summary>
    private async Task<Guid?> CreateLeadAsync(PlatformDbContext db, InboundPayload message, Guid rooftopId, bool ambiguous, DateTime now, CancellationToken ct)
    {
        var accepted = await intake.AcceptAsync(db, LeadInput(message, rooftopId), IntakeOptions.InboundMessage, ct);
        if (accepted.Lead is { } stored)
            return (await ProcessLeadAsync(db, stored, ambiguous, now, ct)).CustomerId;
        if (accepted.TenantClosed || accepted.Status != LeadRawPayloadStatus.Processed)
            return null;

        // The same provider message was already processed (cannot normally happen: its message is checked first). A row released and
        // appended to a customer matched by then has no lead: nothing to attach to (null).
        return await db.Set<Lead>().IgnoreQueryFilters().Where(l => l.RawPayloadId == accepted.RawPayloadId).OrderBy(l => l.CreatedAt)
            .Select(l => (Guid?)l.CustomerId).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Processes the inbound message's lead (<see cref="LeadProcessor"/>, joining this transaction) and returns its customer; the new
    /// customer of an <paramref name="ambiguous"/> sender is flagged <c>PossibleDuplicate</c> (not when the lead was already processed).
    /// </summary>
    private async Task<(Guid CustomerId, bool AlreadyProcessed)> ProcessLeadAsync(
        PlatformDbContext db, LeadReceived lead, bool ambiguous, DateTime now, CancellationToken ct)
    {
        var processed = await processor.ProcessAsync(db, lead, ct);
        var customerId = await db.Set<Lead>().IgnoreQueryFilters().Where(l => l.Id == processed.LeadId).Select(l => l.CustomerId).SingleAsync(ct);
        var already = processed.Outcome == LeadProcessingOutcome.AlreadyProcessed;
        if (ambiguous && !already)
            await db.Set<Customer>().Where(c => c.Id == customerId)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.PossibleDuplicate, true).SetProperty(c => c.UpdatedAt, now), ct);
        return (customerId, already);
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

    /// <summary>The newest consent row for the point (same order as the 360 view and the policy), or null.</summary>
    private static Task<ContactConsent?> LatestAsync(PlatformDbContext db, ContactChannel channel, string point, CancellationToken ct) =>
        ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().Where(c => c.Channel == channel && c.ContactPoint == point))
            .AsNoTracking().FirstOrDefaultAsync(ct);

    private static async Task<bool> AlreadyHandledAsync(
        PlatformDbContext db, string providerId, ContactChannel channel, string point, string evidence, CancellationToken ct) =>
        await db.Set<Message>().IgnoreQueryFilters().AnyAsync(m => m.ProviderMessageId == providerId && m.Direction == Direction.Inbound, ct)
        || await db.Set<ContactConsent>().AnyAsync(c => c.Channel == channel && c.ContactPoint == point && c.EvidenceRef == evidence, ct)
        || (channel == ContactChannel.Sms && await db.Set<SystemSmsRequest>().AnyAsync(r => r.ProviderMessageId == providerId, ct));

    /// <summary>Inserts the system-SMS request unless one exists for the provider message (unique index; a race is absorbed): false then.</summary>
    private static async Task<bool> InsertSystemSmsRequestAsync(
        PlatformDbContext db, Guid id, Guid rooftopId, string to, string kind, string providerId, DateTime now, CancellationToken ct)
    {
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A system SMS needs a tenant context.");
        var actor = db.Tenant.UserId;
        var inserted = await db.Database.ExecuteSqlAsync($"""
            BEGIN TRY
                INSERT crm.SystemSmsRequest (Id, TenantId, RooftopId, [To], Kind, ProviderMessageId, SentAt, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({id}, {tenantId}, {rooftopId}, {to}, {kind}, {providerId}, NULL, {now}, {now}, {actor}, {actor});
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            """, ct);
        return inserted > 0;
    }

    private static string? ProviderId(string? value)
    {
        var s = value?.Trim().Trim('<', '>').Trim();
        if (string.IsNullOrEmpty(s))
            return null;
        return s.Length <= MaxProviderIdLength ? s : s[..MaxProviderIdLength];
    }

    private static (InboundResult Result, string? Rule) Done(InboundResult result, string? rule) => (result, rule);

    /// <summary>Logged once, after the transaction committed (a deadlock retry runs the work again).</summary>
    private InboundResult Logged(InboundResult result, ContactChannel channel, string? rule)
    {
        LogHandled(logger, channel, result.Outcome, rule ?? "none", result.MessageId, result.CustomerId, result.RevocationId);
        return result;
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Inbound {Channel} message: {Outcome} (rule {Rule}); message {MessageId}, customer {CustomerId}, possible revocation {RevocationId}.")]
    private static partial void LogHandled(
        ILogger logger, ContactChannel channel, InboundOutcome outcome, string rule, Guid? messageId, Guid? customerId, Guid? revocationId);
}
