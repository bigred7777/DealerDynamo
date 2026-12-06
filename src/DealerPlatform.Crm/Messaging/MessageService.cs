using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// A staff send request, already shape-parsed by the endpoint. Personal data: prints the ids only. <see cref="AppointmentStartUtc"/>
/// (Task 15 reminders): the appointment the message is about; <c>{{appointment.start}}</c> then renders that start in the readable
/// <see cref="TemplateRenderer.ReminderFormat"/> instead of the customer's next appointment. <see cref="CountsAsResponse"/> (Task 15
/// fix round 1, stored on <see cref="Message.CountsAsResponse"/>): false for automated transactional texts (reminders), which then never
/// record a lead's first response or cancel its SLA job when sent. The unsubscribe footer of commercial email is not an input: the
/// service adds it (<see cref="EmailFooter"/>).
/// </summary>
public sealed record SendMessageInput(
    Guid CustomerId, Guid RooftopId, ContactChannel Channel, string? ContactPoint, Guid? TemplateId, string? Body, string? Subject,
    Guid? LeadId = null, DateTime? AppointmentStartUtc = null, bool CountsAsResponse = true)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("CustomerId = ").Append(CustomerId).Append(", RooftopId = ").Append(RooftopId).Append(", Channel = ").Append(Channel);
        return true;
    }
}

/// <summary>
/// <see cref="FooterUnavailable"/>: an <c>Automated</c> or <c>Marketing</c> email cannot carry its CAN-SPAM footer (the reason is
/// <see cref="EmailFooter.PostalAddressMissing"/> or <see cref="EmailFooter.UnsubscribeKeyMissing"/>); nothing is queued.
/// </summary>
public enum QueueOutcome { Queued, NotFound, Invalid, Denied, Deferred, NoSenderAddress, FooterUnavailable }

/// <param name="Reason">For <see cref="QueueOutcome.Denied"/>: the <see cref="ConsentPolicy"/> slug; for
/// <see cref="QueueOutcome.FooterUnavailable"/>: what is missing.</param>
/// <param name="NotBeforeUtc">For <see cref="QueueOutcome.Deferred"/>: the earliest instant allowed in every candidate zone.</param>
public sealed record QueueResult(
    QueueOutcome Outcome, Guid? MessageId = null, Guid? ConversationId = null, string? Reason = null, DateTime? NotBeforeUtc = null,
    IReadOnlyDictionary<string, string>? Errors = null)
{
    public static QueueResult Invalid(string field, string error) => new(QueueOutcome.Invalid, Errors: new Dictionary<string, string> { [field] = error });
}

public enum SendOutcome { Skipped, Sent, Failed, Deferred }

/// <summary>
/// Outbound email and SMS (Plan 3 Task 11). Stateless (singleton): every call works on the caller's <see cref="PlatformDbContext"/>, so
/// the API (request context), the <c>crm-messages</c> consumer and the <c>crm.message.send</c> job (their transaction's context) share it.
/// Writes only <c>crm.*</c>, the outbox and scheduled jobs. Logs ids, channels and reason slugs only: never a body, subject, address,
/// number or name.
/// <list type="bullet">
/// <item><b>Queue</b> (<see cref="QueueAsync"/>): validates, renders the template (or a free-text body, which may use the same merge
/// fields), resolves the sender (the rooftop's <c>integration.InboundAddress</c> of the channel's kind with <c>Purpose = crm</c>, oldest
/// first; none → <see cref="QueueOutcome.NoSenderAddress"/>), checks consent and quiet hours (<see cref="ConsentPolicy"/>), then
/// gets or creates the <see cref="Conversation"/> (customer, channel, rooftop; unique, <see cref="Conversations"/>), adds the
/// <see cref="Message"/> (Outbound, Queued, with its purpose) and enqueues <c>crm.message.queued {messageId}</c> in one SaveChanges. An
/// <c>Automated</c> or <c>Marketing</c> SMS gets <see cref="SmsStopFooter"/> when rendered, inside the 1600-character limit (Task 12).
/// An <c>Automated</c> or <c>Marketing</c> email gets <see cref="EmailFooter"/> (sender, the rooftop's postal address, an unsubscribe link
/// for the recipient's <c>CustomerEmail</c> row) inside the length limit, and the link is stored on <see cref="Message.ListUnsubscribeUrl"/>
/// for the RFC 8058 headers (final review I3: cadence email as well as campaigns); with no postal address or no signing key it is
/// <see cref="QueueOutcome.FooterUnavailable"/>.
/// An Open possible revocation for the point refuses <c>Automated</c>/<c>Marketing</c> sends (<c>possible-revocation-pending</c>).</item>
/// <item><b>Send</b> (<see cref="SendQueuedAsync"/>): see there.</item>
/// </list>
/// </summary>
public sealed partial class MessageService(
    ITenantSettingsCache settings, IEmailProvider email, ISmsProvider sms, UnsubscribeTokens tokens, TimeProvider time, ILogger<MessageService> logger)
{
    /// <summary><see cref="Activity.Outcome"/> of the timeline note written when a queued message is not sent.</summary>
    public const string FailedOutcome = "message_failed";

    /// <summary>The reason recorded when a manual (transactional or conversational) message meets quiet hours at send time.</summary>
    public const string QuietHoursReason = "quiet-hours";

    /// <summary>
    /// Appended to every <c>Automated</c> and <c>Marketing</c> SMS when it is rendered (Task 12, R35); the 1600-character limit includes it.
    /// Conversational and transactional texts carry none.
    /// </summary>
    public const string SmsStopFooter = " Reply STOP to opt out.";

    /// <summary>
    /// Validates and queues a message for <paramref name="input"/>'s customer. <paramref name="allowedRooftops"/> is where the caller may
    /// send (<c>lead.write</c>); another rooftop, or a customer that does not exist, is <see cref="QueueOutcome.NotFound"/>.
    /// </summary>
    public async Task<QueueResult> QueueAsync(
        PlatformDbContext db, SendMessageInput input, MessagePurpose purpose, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(allowedRooftops);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Sending a message needs a tenant context.");

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        string? point = null;
        if (input.Channel is not (ContactChannel.Sms or ContactChannel.Email))
            errors["channel"] = "Must be Sms or Email.";
        else if (string.IsNullOrWhiteSpace(input.ContactPoint))
            errors["contactPoint"] = "Required.";
        else if ((point = input.Channel == ContactChannel.Sms ? ContactPoints.NormalizePhone(input.ContactPoint) : ContactPoints.NormalizeEmail(input.ContactPoint)) is null)
            errors["contactPoint"] = input.Channel == ContactChannel.Sms ? "Not a valid phone number." : "Not a valid email address.";
        // R34: sizes are checked before any merge-field scan, so an oversized free-text body or subject is a 400 straight away.
        var maxBody = input.Channel == ContactChannel.Sms ? TemplateRenderer.MaxSmsLength : TemplateRenderer.MaxEmailLength;
        if ((input.TemplateId is null) == string.IsNullOrEmpty(input.Body))
            errors["body"] = "Give either templateId or body.";
        else if (input.Body?.Length > maxBody)
            errors["body"] = $"At most {maxBody} characters.";
        else if (TemplateRenderer.Validate(input.Body) is { Count: > 0 } unknownBody)
            errors["body"] = "Unknown merge fields: " + string.Join(", ", unknownBody);
        if (input.Channel == ContactChannel.Sms && input.Subject is not null)
            errors["subject"] = "An SMS has no subject.";
        else if (input.Subject?.Length > TemplateRenderer.MaxSubjectLength)
            errors["subject"] = $"At most {TemplateRenderer.MaxSubjectLength} characters.";
        else if (TemplateRenderer.Validate(input.Subject) is { Count: > 0 } unknownSubject)
            errors["subject"] = "Unknown merge fields: " + string.Join(", ", unknownSubject);
        if (errors.Count > 0)
            return new QueueResult(QueueOutcome.Invalid, Errors: errors);

        if (!allowedRooftops.Contains(input.RooftopId))
            return new QueueResult(QueueOutcome.NotFound);
        var customer = await db.Set<Customer>().AsNoTracking().Where(c => c.Id == input.CustomerId)
            .Select(c => new { c.FirstName, c.LastName }).SingleOrDefaultAsync(ct);
        if (customer is null)
            return new QueueResult(QueueOutcome.NotFound);

        Guid? emailId = null;
        var owned = input.Channel == ContactChannel.Sms
            ? await db.Set<CustomerPhone>().AnyAsync(p => p.CustomerId == input.CustomerId && p.Number == point, ct)
            : (emailId = await db.Set<CustomerEmail>().Where(e => e.CustomerId == input.CustomerId && e.Address == point)
                .OrderBy(e => e.Id).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct)) is not null;
        if (!owned)
            return QueueResult.Invalid("contactPoint", input.Channel == ContactChannel.Sms
                ? "Not one of the customer's phone numbers." : "Not one of the customer's email addresses.");

        if (input.LeadId is { } leadId
            && !await db.Set<Lead>().AnyAsync(l => l.Id == leadId && l.CustomerId == input.CustomerId && l.RooftopId == input.RooftopId, ct))
            return QueueResult.Invalid("leadId", "No such lead for this customer at this rooftop.");

        var subjectText = input.Subject;
        var bodyText = input.Body;
        if (input.TemplateId is { } templateId)
        {
            var template = await db.Set<MessageTemplate>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == templateId, ct);
            if (template is null)
                return QueueResult.Invalid("templateId", "No such template.");
            if (template.Channel != input.Channel)
                return QueueResult.Invalid("templateId", $"The template is for {template.Channel}.");
            if (template.RooftopId is { } at && at != input.RooftopId)
                return QueueResult.Invalid("templateId", "The template belongs to another rooftop.");
            bodyText = template.Body;
            subjectText ??= template.Subject;
        }

        var sender = await SenderAddressAsync(db, input.RooftopId, input.Channel, ct);
        if (sender is null)
            return new QueueResult(QueueOutcome.NoSenderAddress);

        var snapshot = await settings.GetAsync(tenantId, ct);
        var zone = RooftopClock.Zone(snapshot, tenantId, input.RooftopId);
        var now = time.GetUtcNow().UtcDateTime;
        var merge = await MergeDataAsync(db, input.CustomerId, customer.FirstName, customer.LastName, input.RooftopId, zone, now, ct);
        if (input.AppointmentStartUtc is { } appointmentStart)
            merge = merge with { AppointmentStartText = TemplateRenderer.FormatReminderStart(RooftopClock.ToLocal(zone, appointmentStart)) };

        var isEmail = input.Channel == ContactChannel.Email;
        var commercial = purpose is MessagePurpose.Automated or MessagePurpose.Marketing;
        string? unsubscribeUrl = null;
        string? emailFooter = null;
        if (isEmail && commercial)
        {
            // CAN-SPAM (final review I3): every commercial email carries the sender's postal address and a working opt-out.
            var postalAddress = snapshot.Setting(EmailFooter.PostalAddressKey, input.RooftopId);
            var missing = !tokens.CanIssueLinks ? EmailFooter.UnsubscribeKeyMissing
                : string.IsNullOrWhiteSpace(postalAddress) ? EmailFooter.PostalAddressMissing : null;
            if (missing is not null)
            {
                LogRefused(logger, input.Channel, missing);
                return new QueueResult(QueueOutcome.FooterUnavailable, Reason: missing);
            }

            var rooftopName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == input.RooftopId).Select(r => r.Name).SingleOrDefaultAsync(ct);
            unsubscribeUrl = tokens.LinkFor(tenantId, emailId!.Value);
            emailFooter = EmailFooter.Html(rooftopName, postalAddress, unsubscribeUrl);
        }

        var body = TemplateRenderer.Render(bodyText!, merge, htmlEncode: isEmail);
        if (!isEmail && commercial && !string.IsNullOrWhiteSpace(body))
            body += SmsStopFooter;
        if (emailFooter is not null && !string.IsNullOrWhiteSpace(body))
            body += emailFooter;
        var subject = isEmail && subjectText is not null ? SingleLine(TemplateRenderer.Render(subjectText, merge, htmlEncode: false)) : null;
        if (string.IsNullOrWhiteSpace(body))
            return QueueResult.Invalid("body", "The message is empty.");
        var max = isEmail ? TemplateRenderer.MaxEmailLength : TemplateRenderer.MaxSmsLength;
        if (body.Length > max)
            return QueueResult.Invalid("body", isEmail
                ? $"At most {max} characters after merge fields are filled in (including any unsubscribe footer)."
                : $"At most {max} characters after merge fields are filled in (including any opt-out footer).");
        if (subject?.Length > TemplateRenderer.MaxSubjectLength)
            return QueueResult.Invalid("subject", $"At most {TemplateRenderer.MaxSubjectLength} characters after merge fields are filled in.");

        var decision = await DecideAsync(db, input.Channel, point!, purpose, now, QuietHoursWindow.Resolve(snapshot, input.RooftopId, logger), zone, ct);
        switch (decision)
        {
            case ConsentDecision.Denied denied:
                LogRefused(logger, input.Channel, denied.Reason);
                return new QueueResult(QueueOutcome.Denied, Reason: denied.Reason);
            case ConsentDecision.Deferred deferred:
                LogRefused(logger, input.Channel, QuietHoursReason);
                return new QueueResult(QueueOutcome.Deferred, NotBeforeUtc: deferred.NotBeforeUtc);
        }

        // Task 12: one live conversation per (customer, channel, rooftop), safe against a concurrent first message.
        var conversationId = await Conversations.GetOrCreateAsync(db, input.CustomerId, input.Channel, input.RooftopId, subject, now, ct);
        await Conversations.TouchAsync(db, conversationId, now, ct);
        var message = new Message
        {
            TenantId = tenantId, ConversationId = conversationId, Direction = Direction.Outbound, FromAddress = sender, ToAddress = point,
            Subject = subject, Body = body, DeliveryStatus = DeliveryStatus.Queued, SentAt = now, Purpose = purpose, LeadId = input.LeadId,
            CountsAsResponse = input.CountsAsResponse, ListUnsubscribeUrl = unsubscribeUrl,
        };
        db.Add(message);
        db.Outbox.Enqueue(CrmEvents.MessageQueued, new MessageQueuedEvent(message.Id), input.RooftopId);
        await db.SaveChangesAsync(ct);
        LogQueued(logger, input.Channel, message.Id, purpose);
        return new QueueResult(QueueOutcome.Queued, message.Id, conversationId);
    }

    /// <summary>
    /// Sends one queued message, inside the caller's transaction (consumer or job host; the host saves and commits).
    /// <list type="bullet">
    /// <item><b>Status guard.</b> The message row is read with UPDLOCK (held to the host's commit), so concurrent deliveries of the same
    /// message take turns; anything not <c>Outbound</c> + <c>Queued</c> (already Sent, Failed, or gone) is <see cref="SendOutcome.Skipped"/>.</item>
    /// <item><b>Consent re-check</b> with the message's stored purpose (none: <c>Automated</c>, the strictest). Denied →
    /// <c>Failed</c> plus a timeline note (<see cref="FailedOutcome"/>, reason slug only). Deferred → for <c>Automated</c>/<c>Marketing</c>
    /// the <c>crm.message.send</c> job is (re)scheduled at the earliest allowed instant and the message stays Queued; a manual
    /// (transactional or conversational) message is <c>Failed</c> with <see cref="QuietHoursReason"/> rather than delivered hours later.</item>
    /// <item><b>Side effects first (I2).</b> Before the provider call: the conversation's <c>LastMessageAt</c> and, for a
    /// <c>Conversational</c> or <c>Transactional</c> message only, the first response
    /// (<see cref="LeadService.RecordFirstResponseAsync(Guid, DateTime, CancellationToken)"/>, which also cancels the SLA job): of the
    /// message's <c>LeadId</c> when set, otherwise of the customer's open (New/Working) leads at the conversation's rooftop that have none.
    /// Automated and marketing messages are never a response, nor is one stored with <c>CountsAsResponse = false</c> (reminders). All of it rolls back if the provider throws.</item>
    /// <item><b>Send.</b> The provider is called with the stored From/To/Subject/Body and the message id as idempotency key; afterwards
    /// only <c>Sent</c>, <c>ProviderMessageId</c> and <c>SentAt</c> = now are set in memory (no database call); the host commits them. A
    /// provider exception propagates (the host rolls back and retries).</item>
    /// </list>
    /// <b>Remaining at-least-once risk:</b> if the provider accepts the message and the commit then fails (or the worker dies before it),
    /// the row is still Queued and a redelivery sends again. The guard cannot close that window (the provider is outside the transaction);
    /// real providers must dedupe on <see cref="OutboundSms.MessageId"/>/<see cref="OutboundEmail.MessageId"/>.
    /// </summary>
    public async Task<SendOutcome> SendQueuedAsync(PlatformDbContext db, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Sending a message needs a tenant context.");
        var message = await db.Set<Message>()
            .FromSql($"SELECT * FROM crm.Message WITH (UPDLOCK, ROWLOCK) WHERE Id = {messageId}")
            .SingleOrDefaultAsync(ct);
        if (message is null || message.Direction != Direction.Outbound || message.DeliveryStatus != DeliveryStatus.Queued)
        {
            LogSkipped(logger, messageId);
            return SendOutcome.Skipped;
        }

        var conversation = await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == message.ConversationId, ct);
        var now = time.GetUtcNow().UtcDateTime;
        if (conversation is not { RooftopId: { } rooftopId } || message.ToAddress is null || message.FromAddress is null
            || conversation.Channel is not (ContactChannel.Sms or ContactChannel.Email))
        {
            Fail(db, message, conversation, conversation?.Channel, "message-incomplete", now);
            return SendOutcome.Failed;
        }

        var channel = conversation.Channel;
        var purpose = message.Purpose ?? MessagePurpose.Automated;
        var snapshot = await settings.GetAsync(tenantId, ct);
        var zone = RooftopClock.Zone(snapshot, tenantId, rooftopId);
        var decision = await DecideAsync(db, channel, message.ToAddress, purpose, now, QuietHoursWindow.Resolve(snapshot, rooftopId, logger), zone, ct);
        switch (decision)
        {
            case ConsentDecision.Denied denied:
                Fail(db, message, conversation, channel, denied.Reason, now);
                return SendOutcome.Failed;
            case ConsentDecision.Deferred deferred when purpose is MessagePurpose.Automated or MessagePurpose.Marketing:
                await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageSendJob, message.Id, deferred.NotBeforeUtc, ct);
                LogDeferred(logger, channel, message.Id, deferred.NotBeforeUtc);
                return SendOutcome.Deferred;
            case ConsentDecision.Deferred:
                Fail(db, message, conversation, channel, QuietHoursReason, now);
                return SendOutcome.Failed;
        }

        // I2: every database write of a send happens BEFORE the provider call, in the host's transaction, so a provider exception rolls
        // all of it back. After the call only the message's own fields change, in memory, and the host's SaveChanges/commit writes them.
        // FOLLOW-UP (before any real provider): a two-phase design (commit a "Sending" state before the call, then "Sent" after it, with
        // a reaper for rows stuck in Sending) is required; until then a provider success followed by a failed commit can resend.
        // I3: a set-based, forward-only UPDATE (not the tracked entity), so an inbound reply touching the thread during this send never
        // fails the host's commit after the provider call; it waits for this transaction instead. Still before the provider call (I2).
        await Conversations.TouchAsync(db, conversation.Id, now, ct);
        var answered = 0;
        // Task 15 fix round 1: a message queued with CountsAsResponse = false (an appointment reminder) is never a response.
        if (purpose is MessagePurpose.Conversational or MessagePurpose.Transactional && message.CountsAsResponse)
        {
            List<Guid> leads = message.LeadId is { } leadId
                ? [leadId]
                : await db.Set<Lead>()
                    .Where(l => l.CustomerId == conversation.CustomerId && l.RooftopId == rooftopId && l.FirstResponseAt == null
                        && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working))
                    .Select(l => l.Id).ToListAsync(ct);
            var jobs = new SqlJobScheduler(db);
            foreach (var id in leads)
            {
                if (await LeadService.RecordFirstResponseAsync(db, jobs, id, now, now, ct))
                    answered++;
            }
        }

        var result = channel == ContactChannel.Sms
            ? await sms.SendAsync(new OutboundSms(message.Id, message.FromAddress, message.ToAddress, message.Body), ct)
            : await email.SendAsync(new OutboundEmail(message.Id, message.FromAddress, message.ToAddress, message.Subject, message.Body, EmailHeaders(message)), ct);
        var providerId = result.ProviderMessageId;
        message.ProviderMessageId = providerId.Length > 200 ? providerId[..200] : providerId;
        message.DeliveryStatus = DeliveryStatus.Sent;
        message.SentAt = now;
        LogSent(logger, channel, message.Id, answered);
        return SendOutcome.Sent;
    }

    /// <summary>
    /// RFC 8058 one-click unsubscribe headers for a message that has <see cref="Message.ListUnsubscribeUrl"/> (marketing email, Task 16);
    /// null otherwise.
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? EmailHeaders(Message message) =>
        string.IsNullOrEmpty(message.ListUnsubscribeUrl)
            ? null
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [ListUnsubscribeHeader] = "<" + message.ListUnsubscribeUrl + ">",
                [ListUnsubscribePostHeader] = ListUnsubscribeOneClick,
            };

    public const string ListUnsubscribeHeader = "List-Unsubscribe";
    public const string ListUnsubscribePostHeader = "List-Unsubscribe-Post";
    public const string ListUnsubscribeOneClick = "List-Unsubscribe=One-Click";

    private void Fail(PlatformDbContext db, Message message, Conversation? conversation, ContactChannel? channel, string reason, DateTime now)
    {
        message.DeliveryStatus = DeliveryStatus.Failed;
        if (conversation is not null)
        {
            db.Add(new Activity
            {
                // A system note: no Direction (R34), so it is never counted as contact with the customer.
                TenantId = message.TenantId, CustomerId = conversation.CustomerId, LeadId = message.LeadId, Kind = ActivityKind.Note, Direction = null,
                Outcome = FailedOutcome, Body = $"{channel?.ToString() ?? "Outbound"} message {message.Id} was not sent: {reason}.", OccurredAt = now,
            });
        }

        LogFailed(logger, message.Id, reason);
    }

    /// <summary>The consent decision for one contact point: its full consent history, any open possible revocation, the candidate zones and the rooftop's window.</summary>
    private static async Task<ConsentDecision> DecideAsync(
        PlatformDbContext db, ContactChannel channel, string point, MessagePurpose purpose, DateTime now, QuietHoursWindow window,
        TimeZoneInfo rooftopZone, CancellationToken ct)
    {
        var history = await db.Set<ContactConsent>().AsNoTracking().Where(c => c.Channel == channel && c.ContactPoint == point).ToListAsync(ct);
        // Task 12 (R35): an Open possible revocation pauses automated and marketing sends to the point.
        var flagged = await RevocationService.HasOpenFlagAsync(db, channel, point, ct);
        IReadOnlyList<TimeZoneInfo> zones = channel == ContactChannel.Sms ? QuietHours.CandidateZones(point, rooftopZone) : [rooftopZone];
        return ConsentPolicy.Check(channel, point, purpose, now, window, zones, history, flagged);
    }

    /// <summary>The rooftop's sender for the channel: its oldest live <c>Purpose = crm</c> inbound address of the matching kind.</summary>
    internal static Task<string?> SenderAddressAsync(PlatformDbContext db, Guid rooftopId, ContactChannel channel, CancellationToken ct)
    {
        var kind = channel == ContactChannel.Sms ? InboundAddressKind.Sms : InboundAddressKind.Email;
        return db.Set<InboundAddress>().AsNoTracking()
            .Where(a => a.RooftopId == rooftopId && a.Kind == kind && a.Purpose == InboundPurposes.Crm)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => a.Address).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Merge values: the customer; the sending user (none in a worker); the rooftop's name and its crm SMS number (<c>rooftop.phone</c>:
    /// the store's texting number; Rooftop has no phone column); the vehicle of the customer's newest open lead at the rooftop; the start of
    /// their next scheduled or confirmed appointment there, in rooftop-local time.
    /// </summary>
    private static async Task<MergeData> MergeDataAsync(
        PlatformDbContext db, Guid customerId, string? firstName, string? lastName, Guid rooftopId, TimeZoneInfo zone, DateTime now, CancellationToken ct)
    {
        var user = db.Tenant.UserId is { } userId
            ? await db.Set<User>().AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.DisplayName, u.Email }).SingleOrDefaultAsync(ct)
            : null;
        var rooftopName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == rooftopId).Select(r => r.Name).SingleOrDefaultAsync(ct);
        var phone = await SenderAddressAsync(db, rooftopId, ContactChannel.Sms, ct);
        var lead = await db.Set<Lead>().AsNoTracking()
            .Where(l => l.CustomerId == customerId && l.RooftopId == rooftopId && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working))
            .OrderByDescending(l => l.ReceivedAt)
            .Select(l => new { l.DesiredYear, l.DesiredMake, l.DesiredModel }).FirstOrDefaultAsync(ct);
        var appointment = await db.Set<Appointment>().AsNoTracking()
            .Where(a => a.CustomerId == customerId && a.RooftopId == rooftopId && a.ScheduledStart >= now
                && (a.Status == AppointmentStatus.Scheduled || a.Status == AppointmentStatus.Confirmed))
            .OrderBy(a => a.ScheduledStart).Select(a => (DateTime?)a.ScheduledStart).FirstOrDefaultAsync(ct);
        return new MergeData(
            firstName, lastName, user?.DisplayName, user?.Email, rooftopName, phone, lead?.DesiredYear, lead?.DesiredMake, lead?.DesiredModel,
            appointment is { } start ? RooftopClock.ToLocal(zone, start) : null);
    }

    /// <summary>A subject is one header line: CR, LF and other control characters become spaces.</summary>
    private static string SingleLine(string text) =>
        string.Create(text.Length, text, static (span, s) =>
        {
            for (var i = 0; i < s.Length; i++)
                span[i] = char.IsControl(s[i]) ? ' ' : s[i];
        }).Trim();

    [LoggerMessage(Level = LogLevel.Information, Message = "Queued {Channel} message {MessageId} ({Purpose}).")]
    private static partial void LogQueued(ILogger logger, ContactChannel channel, Guid messageId, MessagePurpose purpose);

    [LoggerMessage(Level = LogLevel.Information, Message = "Refused to queue a {Channel} message: {Reason}.")]
    private static partial void LogRefused(ILogger logger, ContactChannel channel, string reason);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Message {MessageId} is not a queued outbound message; nothing to send.")]
    private static partial void LogSkipped(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Channel} message {MessageId} deferred by quiet hours until {NotBeforeUtc:O}.")]
    private static partial void LogDeferred(ILogger logger, ContactChannel channel, Guid messageId, DateTime notBeforeUtc);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} was not sent: {Reason}.")]
    private static partial void LogFailed(ILogger logger, Guid messageId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent {Channel} message {MessageId}; first response recorded on {LeadCount} lead(s).")]
    private static partial void LogSent(ILogger logger, ContactChannel channel, Guid messageId, int leadCount);
}
