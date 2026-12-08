using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Usage;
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

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// The two-phase send of one queued outbound message (Plan 4 Task 1, spec 7.1): claim, provider call, outcome. Replaces the Plan 3 send
/// that called the provider inside the host's transaction (a provider success followed by a failed commit resent the message). Stateless
/// (singleton). Logs ids, channels, attempts, kinds, code slugs and exception types only: never a body, subject, address, number, name or
/// exception message.
/// <list type="number">
/// <item><b>Claim</b> (<see cref="ClaimAsync"/>): one short transaction of its own, committed before the provider is called: the status
/// guard (the row read with UPDLOCK; only <c>Outbound</c> + <c>Queued</c> is claimed, so a redelivery of a message already Sending, Sent or
/// Failed is skipped), the sending gate (Plan 4 Task 6, <see cref="IMessagingProviderResolver"/>: Blocked → Failed with its reason plus one
/// timeline note, and for a Marketing message its campaign recipient released, <see cref="CampaignRelease"/>, user decision Q1; Ready gives the provider, the connection and the sender address, stored as <c>FromAddress</c>), then (Plan 4 Task 7) the
/// allowance (<see cref="AllowanceGate"/>: <see cref="AllowanceGate.ExceededReason"/> → Failed plus one timeline note, no provider call), the consent and quiet-hours decision (Denied → Failed plus a timeline note; then, user decision 5, for an email the recipient point's undeliverable flag: <see cref="UndeliverableEmails.SendDeniedReason"/> → Failed plus a timeline note, no provider call, any purpose; Deferred → <c>crm.message.send</c>
/// rescheduled for Automated/Marketing, Failed with <see cref="MessageService.QuietHoursReason"/> for manual messages) and the
/// conversation's <c>LastMessageAt</c> (I3: set-based, forward-only). Then the message becomes <see cref="DeliveryStatus.Sending"/>:
/// <c>SendAttempt</c> + 1, <c>SendingStartedAt</c> = now, <c>SendLeaseUntil</c> = now + <see cref="SendOptions.LeaseDuration"/>,
/// <c>BodyHash</c> = SHA-256 of the body, (Task 8, ruling R12) <c>ConsentCapturedBy</c> = who captured the consent that qualified an Automated or
/// Marketing SMS (null otherwise), and (Task 2) the reaper's <see cref="CrmEvents.MessageReapJob"/> is scheduled for the lease end in
/// the same transaction.</item>
/// <item><b>Provider call</b> (<see cref="SendClaimedAsync"/>) with no transaction open on the send's contexts and without the caller's
/// token (fix round 1, M1: a scheduler run budget must not cut a send short; the provider's HTTP timeout bounds it). Cancelled before the
/// call → back to Queued (M2). A <see cref="ProviderSendException"/> carries its kind. An outcome that cannot be known (I1, ruling R3: any
/// <see cref="OperationCanceledException"/>, a <see cref="TimeoutException"/>, an <see cref="HttpRequestException"/> other than a failure
/// to connect, or <see cref="ProviderFailureKind.Unknown"/>) records nothing: the message stays Sending for the reaper (Task 2) and is
/// never resent automatically. Any other exception is <see cref="ProviderFailureKind.Transient"/>.</item>
/// <item><b>Outcome</b> (<see cref="RecordOutcomeAsync"/>): a second transaction of its own, applied only while the message is still
/// Sending with the same attempt; it cancels the reaper's job (Task 2). Accepted → <see cref="MarkSentAsync"/>: Sent, provider id, <c>SentAt</c>, the usage
/// metered (Task 7: the provider's segment count, else <see cref="SmsSegments"/>; email 1), and (I2) the first response of
/// a Conversational/Transactional message with <c>CountsAsResponse</c>, stamped with the claim's time, with its SLA-job cancel; Transient →
/// Queued again (attempt kept), and the exception is rethrown so the consumer or job host retries, unless the attempt has reached
/// <see cref="SendOptions.MaxAttempts"/> (then Failed, <see cref="AttemptsExhaustedReason"/>, not rethrown); Permanent → Failed plus a note carrying
/// the code; Expired → Failed (<see cref="ExpiredReason"/>); OptedOut → Failed plus a note, and a CRM OptOut
/// (<see cref="ProviderOptOutSource"/>) through <see cref="RevocationService.ProviderOptOutAsync"/>. A Permanent, Expired or OptedOut
/// failure also stores the provider's code on <c>ProviderFailureCode</c> (Task 8: the third-party consent kill switch counts complaints by
/// it).</item>
/// </list>
/// A failure between the provider call and the outcome's commit leaves the message Sending until its lease ends; it is never sent again
/// by a redelivery (the claim only accepts Queued). Resolving such messages is the job of <see cref="SendReaperJobHandler"/> (Task 2), which
/// settles a send it confirms through <see cref="MarkSentAsync"/> so the first response is recorded there too. The provider call's
/// classification is shared with system texts (<see cref="ProviderCall"/>, <see cref="SystemSmsSender"/>).
/// </summary>
public partial class MessageSender(
    ITenantSettingsCache settings, IMessagingProviderResolver providers, RevocationService revocations, UsageMeter usage, AllowanceGate allowance,
    SendOptions options, TimeProvider time, ILogger<MessageSender> logger)
{
    /// <summary>The <c>ContactConsent.Source</c> of an opt-out a provider reported (<see cref="ProviderFailureKind.OptedOut"/>).</summary>
    public const string ProviderOptOutSource = "provider-optout";

    /// <summary>The code given to an exception a provider threw without classifying it (treated as Transient).</summary>
    public const string UnclassifiedCode = "provider-unclassified";

    /// <summary>The code of the Transient outcome recorded when the send is cancelled after its claim, before the provider call (M2).</summary>
    public const string CancelledBeforeSendCode = "cancelled-before-send";

    /// <summary>
    /// Final fix wave (F4): the code of the Transient outcome recorded when too little of the claim's lease is left to call the provider (less
    /// than <see cref="PreSendLeaseMargin"/>): nothing was sent, and a call now could outlive the lease and race the reaper.
    /// </summary>
    public const string LeaseExpiredBeforeSendCode = "lease-expired-before-send";

    /// <summary>F4: the lease a provider call needs left when it starts: the provider's send timeout plus 5 seconds.</summary>
    public static readonly TimeSpan PreSendLeaseMargin =
        (Twilio.TwilioClient.SendTimeout > SendGrid.SendGridClient.SendTimeout ? Twilio.TwilioClient.SendTimeout : SendGrid.SendGridClient.SendTimeout)
        + TimeSpan.FromSeconds(5);

    /// <summary>
    /// Final fix wave (T2): whether a Transient failure code is one found before anything reached the provider (a connection secret or route key
    /// that could not be read, a send cancelled or out of lease before the call). Such a failure does not count towards
    /// <see cref="SendOptions.MaxAttempts"/>: no provider call was spent.
    /// </summary>
    public static bool IsPreSendCode(string? code) => code is not null
        && (code == CancelledBeforeSendCode || code == LeaseExpiredBeforeSendCode
            || code.EndsWith("-secret-unavailable", StringComparison.Ordinal) || code.EndsWith("-no-route-key", StringComparison.Ordinal)
            || code.EndsWith("-route-key-unreadable", StringComparison.Ordinal));

    /// <summary>Whether the claim's lease leaves too little time to call the provider (F4).</summary>
    internal static bool LeaseTooShort(DateTime leaseUntilUtc, DateTime nowUtc) => nowUtc >= leaseUntilUtc - PreSendLeaseMargin;

    /// <summary>The failure reason of an <see cref="ProviderFailureKind.Expired"/> send (spec 7.1).</summary>
    public const string ExpiredReason = "expired-quiet-hours";

    /// <summary>
    /// The failure reason of a send whose outcome stayed unknown past the reaper's grace (Task 2, spec 7.1): never resent automatically.
    /// </summary>
    public const string UnknownOutcomeReason = "send-outcome-unknown";

    /// <summary>The failure reason of a send that would be requeued at or past <see cref="SendOptions.MaxAttempts"/> (Task 2 fix round 1, M3).</summary>
    public const string AttemptsExhaustedReason = "send-attempts-exhausted";

    /// <summary>
    /// Sends one queued message: claims it on a new context (<see cref="PlatformDbContext.CreateSibling"/> of <paramref name="db"/>, so the
    /// claim commits on its own even while a host transaction is open on <paramref name="db"/>; nothing is written through
    /// <paramref name="db"/> itself), then <see cref="SendClaimedAsync"/>. Returns what the claim decided when nothing was claimed.
    /// <para>
    /// <b>Self-block hazard (M7):</b> the claim and the outcome run on other connections, so a caller must not hold locks on the message, its
    /// conversation, its leads or the recipient's consent rows in a transaction of its own on <paramref name="db"/>: the sibling would wait
    /// for them and the send would block until the command timeout. The consumer and job hosts' transactions hold only their inbox row (or
    /// nothing) when they call this.
    /// </para>
    /// </summary>
    public async Task<SendOutcome> SendAsync(PlatformDbContext db, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var openContext = db.CreateSiblingFactory();
        SendClaim? claim;
        SendOutcome outcome;
        await using (var claimDb = openContext())
            (claim, outcome) = await ClaimCoreAsync(claimDb, openContext, messageId, ct);
        return claim is null ? outcome : await SendClaimedAsync(claim, ct);
    }

    /// <summary>
    /// Claims the message in a transaction of its own on <paramref name="db"/> (which must have none open) and commits; see
    /// <see cref="MessageSender"/>. Null when nothing was claimed: the message is not Queued (skipped), was failed (denied, quiet hours for a
    /// manual message, incomplete) or was deferred. A deadlock victim is run again (<see cref="LeadTransaction"/>).
    /// </summary>
    public async Task<SendClaim?> ClaimAsync(PlatformDbContext db, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return (await ClaimCoreAsync(db, db.CreateSiblingFactory(), messageId, ct)).Claim;
    }

    /// <summary>
    /// Calls the provider for <paramref name="claim"/> (no transaction open, and without <paramref name="ct"/>: see
    /// <see cref="MessageSender"/>), then records the outcome on a new context with <see cref="RecordOutcomeAsync"/>, which runs to the end
    /// even if <paramref name="ct"/> is cancelled meanwhile. <paramref name="ct"/> already cancelled → the claim is recorded as Transient
    /// (Queued again) and the cancellation is thrown. A Transient failure that was recorded is rethrown, so the host retries the message. An
    /// unknown outcome returns <see cref="SendOutcome.Unknown"/> without recording anything (the message stays Sending).
    /// </summary>
    public async Task<SendOutcome> SendClaimedAsync(SendClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        if (ct.IsCancellationRequested)
        {
            await RecordAsync(claim, null, new ProviderSendException(ProviderFailureKind.Transient, CancelledBeforeSendCode));
            ct.ThrowIfCancellationRequested();
        }

        // F4: the provider is never called with less than the call's own timeout (plus a margin) left on the lease: past the lease the reaper
        // may already be settling this attempt. Nothing was sent, so it is a Transient pre-send failure (queued again and rethrown for a retry).
        if (LeaseTooShort(claim.LeaseUntil, time.GetUtcNow().UtcDateTime))
        {
            LogLeaseTooShort(logger, claim.MessageId, claim.Attempt);
            var expired = new ProviderSendException(ProviderFailureKind.Transient, LeaseExpiredBeforeSendCode);
            var recorded = await RecordAsync(claim, null, expired);
            if (recorded == SendOutcome.Requeued)
                throw expired;
            return recorded;
        }

        var call = await ProviderCall.InvokeAsync(() => claim.Channel == ContactChannel.Sms
            ? (claim.Sms ?? throw new InvalidOperationException("The claim carries no SMS provider."))
                .SendAsync(claim.Connection, new OutboundSms(claim.MessageId, claim.From, claim.To, claim.Body, claim.ValidityPeriodSeconds), CancellationToken.None)
            : (claim.Email ?? throw new InvalidOperationException("The claim carries no email provider."))
                .SendAsync(claim.Connection, new OutboundEmail(claim.MessageId, claim.From, claim.To, claim.Subject, claim.Body, claim.Headers)
                {
                    FromName = claim.FromName, ReplyTo = claim.ReplyTo,
                }, CancellationToken.None));
        if (call.IsUnknown)
        {
            // I1 (R3): the provider may or may not have accepted it. Nothing is recorded: the reaper settles it after the lease.
            LogOutcomeUnknown(logger, claim.MessageId, claim.Attempt, call.UnknownCause!.GetType().Name);
            return SendOutcome.Unknown;
        }

        var outcome = await RecordAsync(claim, call.Result, call.Failure);
        if (outcome == SendOutcome.Requeued)
            call.Thrown!.Throw();
        return outcome;
    }

    /// <summary>Whether a provider exception leaves the outcome unknown: see <see cref="ProviderCall.IsUnknownOutcome"/>.</summary>
    internal static bool IsUnknownOutcome(Exception e) => ProviderCall.IsUnknownOutcome(e);

    /// <summary>Records an outcome of <paramref name="claim"/> on a new context, to the end (no cancellation).</summary>
    private async Task<SendOutcome> RecordAsync(SendClaim claim, ProviderSendResult? result, ProviderSendException? failure)
    {
        await using var db = claim.OpenContext();
        return await RecordOutcomeAsync(db, claim.MessageId, claim.Attempt, result, failure, CancellationToken.None);
    }

    /// <summary>
    /// Records the outcome of attempt <paramref name="attempt"/> in a transaction of its own on <paramref name="db"/> (which must have none
    /// open): exactly one of <paramref name="result"/> (accepted) and <paramref name="failure"/>. Applied only while the message is Sending
    /// with <c>SendAttempt == attempt</c>; otherwise nothing changes and the result is <see cref="SendOutcome.Skipped"/> (a stale outcome:
    /// the reaper settled it, or a later attempt owns it). Returns <see cref="SendOutcome.Sent"/>, <see cref="SendOutcome.Requeued"/>
    /// (Transient) or <see cref="SendOutcome.Failed"/>. Virtual so tests can make the outcome's commit fail.
    /// </summary>
    public virtual async Task<SendOutcome> RecordOutcomeAsync(
        PlatformDbContext db, Guid messageId, int attempt, ProviderSendResult? result, ProviderSendException? failure, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if ((result is null) == (failure is null))
            throw new ArgumentException("Give exactly one of result and failure.");
        if (failure?.Kind == ProviderFailureKind.Unknown)
            throw new ArgumentException("An unknown outcome is not recorded: the message stays Sending for the reaper.", nameof(failure));
        _ = db.Tenant.TenantId ?? throw new InvalidOperationException("Recording a send outcome needs a tenant context.");
        RequireNoTransaction(db);
        return await LeadTransaction.RunAsync(db, async token =>
        {
            var message = await LockAsync(db, messageId, token);
            if (message is null || message.DeliveryStatus != DeliveryStatus.Sending || message.SendAttempt != attempt)
            {
                LogStaleOutcome(logger, messageId, attempt);
                return SendOutcome.Skipped;
            }

            var now = time.GetUtcNow().UtcDateTime;
            message.SendLeaseUntil = null;
            // Task 2: the outcome is known, so the reaper has nothing to do (a requeued message's next claim schedules it again).
            await new SqlJobScheduler(db).CancelAsync(CrmEvents.MessageReapJob, messageId, token);
            if (result is not null)
            {
                await MarkSentAsync(db, message, result.ProviderMessageId, now, now, result.Segments, token);
                // Plan 4 Task 9: a status callback that came before this outcome is applied now that the message is Sent.
                await ApplyPendingAsync(db, message, token);
                return SendOutcome.Sent;
            }

            // Fix round 1 (M1): a status callback already proved the provider accepted this send (e.g. a 5xx after acceptance): whatever the
            // call reported, it is Sent (metered once), never requeued or failed.
            if (message.PendingProviderMessageId is { Length: > 0 } proven)
            {
                LogProvenDespiteFailure(logger, messageId, attempt, failure!.Kind, failure.Code);
                await MarkSentAsync(db, message, proven, now, now, null, token);
                await ApplyPendingAsync(db, message, token);
                return SendOutcome.Sent;
            }

            var conversation = await db.Set<Conversation>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.ConversationId, token);
            if (failure!.Kind == ProviderFailureKind.Transient && attempt >= options.MaxAttempts && !IsPreSendCode(failure.Code))
            {
                // M3: no more attempts: failed instead of requeued (and not rethrown, so the host does not retry). T2: a pre-send failure
                // spent no provider call and does not count.
                LogProviderRefused(logger, messageId, attempt, failure.Kind, failure.Code);
                Fail(db, message, conversation, conversation?.Channel, AttemptsExhaustedReason, now);
                return SendOutcome.Failed;
            }

            if (failure.Kind == ProviderFailureKind.Transient)
            {
                // The attempt number stays: the next claim takes the next one, so a late outcome of this attempt stays stale.
                message.DeliveryStatus = DeliveryStatus.Queued;
                message.SendingStartedAt = null;
                ClearPending(message);
                LogRequeued(logger, messageId, attempt, failure.Code);
                return SendOutcome.Requeued;
            }

            // Plan 4 Task 8: the provider's code (a slug, never text) for the kill switch's complaint count.
            message.ProviderFailureCode = failure.Code is { Length: > 0 } code
                ? code.Length > Message.MaxProviderFailureCodeLength ? code[..Message.MaxProviderFailureCodeLength] : code
                : null;
            var reason = failure.Kind switch
            {
                ProviderFailureKind.OptedOut => $"{ProviderOptOutSource} ({failure.Code})",
                ProviderFailureKind.Expired => ExpiredReason,
                _ => failure.Code,
            };
            LogProviderRefused(logger, messageId, attempt, failure.Kind, failure.Code);
            Fail(db, message, conversation, conversation?.Channel, reason, now);
            if (failure.Kind == ProviderFailureKind.OptedOut && conversation is { Channel: ContactChannel.Sms or ContactChannel.Email }
                && message.ToAddress is { } point)
                await revocations.ProviderOptOutAsync(db, conversation.CustomerId, conversation.Channel, point, ProviderOptOutSource,
                    $"{failure.Code};message:{message.Id}", token);
            return SendOutcome.Failed;
        }, ct);
    }

    /// <summary>
    /// Settles a Sending message as Sent in the caller's open transaction (the caller saves): provider id (cut to 200 characters),
    /// <c>SentAt</c> = <paramref name="sentAtUtc"/> (the provider's timestamp; the outcome path passes the outcome time), else the claim's
    /// time (<c>SendingStartedAt</c>), else <paramref name="now"/>, so the reaper never stamps its settle time as the send time (fix round 2,
    /// N4). Then (I2), for a Conversational or Transactional message with <c>CountsAsResponse</c>, the first response stamped with the
    /// claim's time, with its SLA-job cancel: of the message's <c>LeadId</c> when set, otherwise of the customer's open (New/Working) leads at
    /// the conversation's rooftop that have none and were received by the claim's time (N1: a lead that arrived after the claim is not
    /// answered by it). Automated and marketing messages are never a response, nor is a reminder (<c>CountsAsResponse = false</c>). For the
    /// outcome and, later, the reaper. Returns how many leads it answered.
    /// <para>
    /// Plan 4 Task 7: this is the one Sending → Sent transition of a message, so it meters the send here, in the same transaction
    /// (<see cref="UsageMeter.AddAsync"/>, at the conversation's rooftop, tenant level when it has none): an SMS counts
    /// <paramref name="segments"/> (the provider's count) or else <see cref="SmsSegments.Count"/> of the body sent; an email counts 1. A send
    /// settled by the reaper (no provider count) is computed from the body. Crossing alerts are written with it (outbox and ops note).
    /// </para>
    /// </summary>
    /// <exception cref="InvalidOperationException">No transaction is open on <paramref name="db"/>, or the message is not Sending (N3).</exception>
    internal async Task<int> MarkSentAsync(
        PlatformDbContext db, Message message, string providerMessageId, DateTime now, DateTime? sentAtUtc = null, int? segments = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentException.ThrowIfNullOrEmpty(providerMessageId);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Settling a send as Sent needs the caller's open transaction.");
        if (message.DeliveryStatus != DeliveryStatus.Sending)
            throw new InvalidOperationException($"Only a Sending message can be settled as Sent (message {message.Id} is {message.DeliveryStatus}).");
        message.ProviderMessageId = providerMessageId.Length > 200 ? providerMessageId[..200] : providerMessageId;
        message.DeliveryStatus = DeliveryStatus.Sent;
        message.SentAt = sentAtUtc is { } given ? DateTime.SpecifyKind(given.Kind == DateTimeKind.Local ? given.ToUniversalTime() : given, DateTimeKind.Utc)
            : message.SendingStartedAt ?? now;
        message.SendLeaseUntil = null;
        var conversation = await db.Set<Conversation>().AsNoTracking()
            .Where(c => c.Id == message.ConversationId).Select(c => new { c.CustomerId, c.RooftopId, c.Channel }).SingleOrDefaultAsync(ct);
        var answered = 0;
        var purpose = message.Purpose ?? MessagePurpose.Automated;
        // Task 15 fix round 1: a message queued with CountsAsResponse = false (an appointment reminder) is never a response.
        if (purpose is MessagePurpose.Conversational or MessagePurpose.Transactional && message.CountsAsResponse)
        {
            var at = message.SendingStartedAt ?? now;
            List<Guid> leads = message.LeadId is { } leadId
                ? [leadId]
                : conversation is { RooftopId: { } rooftopId }
                    ? await db.Set<Lead>()
                        .Where(l => l.CustomerId == conversation.CustomerId && l.RooftopId == rooftopId && l.FirstResponseAt == null
                            && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working) && l.ReceivedAt <= at)
                        .Select(l => l.Id).ToListAsync(ct)
                    : [];
            var jobs = new SqlJobScheduler(db);
            foreach (var id in leads)
            {
                if (await LeadService.RecordFirstResponseAsync(db, jobs, id, at, now, ct))
                    answered++;
            }
        }

        // Metered last (fix round 1, M3), so the usage row's X lock is held for the shortest time; in the period of the send time (the
        // reaper's settle can come after a month boundary).
        if (conversation is { Channel: ContactChannel.Sms or ContactChannel.Email })
        {
            var sms = conversation.Channel == ContactChannel.Sms;
            var units = sms ? segments is > 0 ? segments.Value : SmsSegments.Count(message.Body) : 1;
            await usage.AddAsync(db, message.TenantId, conversation.RooftopId, sms ? ProviderChannel.Sms : ProviderChannel.Email, units, message.SentAt, ct);
        }

        LogSent(logger, message.Id, message.SendAttempt, answered);
        return answered;
    }

    /// <summary>
    /// Plan 4 Task 9: applies a status the provider reported for a message that is Sent (or later), in the caller's open transaction:
    /// <see cref="DeliveryStatus.Delivered"/> over Sent; <see cref="DeliveryStatus.Failed"/> over Sent (never over Delivered) with the
    /// provider's error code on <c>ProviderFailureCode</c> (so carrier complaints reported after acceptance reach the kill switch), and for
    /// Twilio's opt-out code a CRM OptOut as on the send path (<see cref="ProviderOptOutSource"/>, evidence <c>{code};message:{id}</c>);
    /// Sent changes nothing. Returns whether anything changed.
    /// </summary>
    internal async Task<bool> ApplyProviderStatusAsync(
        PlatformDbContext db, Message message, DeliveryStatus status, string? errorCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(message);
        switch (status)
        {
            case DeliveryStatus.Delivered when message.DeliveryStatus == DeliveryStatus.Sent:
                message.DeliveryStatus = DeliveryStatus.Delivered;
                return true;
            case DeliveryStatus.Failed when message.DeliveryStatus == DeliveryStatus.Sent:
                message.DeliveryStatus = DeliveryStatus.Failed;
                message.ProviderFailureCode = CutCode(errorCode);
                LogFailedAfterSent(logger, message.Id, message.ProviderFailureCode ?? "-");
                await ProviderOptOutIfReportedAsync(db, message, errorCode, ct);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// Plan 4 Task 9: applies and clears the message's pending provider status (an early status callback), once it is Sent. Applied only
    /// when the callback's provider id is the one the message was settled with; a different id is dropped (logged).
    /// </summary>
    internal async Task ApplyPendingAsync(PlatformDbContext db, Message message, CancellationToken ct)
    {
        if (message.PendingProviderStatus is not { } pending)
            return;
        var code = message.PendingProviderErrorCode;
        var pendingId = message.PendingProviderMessageId;
        message.PendingProviderStatus = null;
        message.PendingProviderErrorCode = null;
        message.PendingProviderMessageId = null;
        if (pendingId is not null && !string.Equals(pendingId, message.ProviderMessageId, StringComparison.Ordinal))
        {
            LogPendingMismatch(logger, message.Id);
            return;
        }

        await ApplyProviderStatusAsync(db, message, pending, code, ct);
    }

    /// <summary>Fix round 1 (M1): forgets an early callback's pending status (on a requeue: the next attempt is a different send).</summary>
    internal static void ClearPending(Message message)
    {
        message.PendingProviderStatus = null;
        message.PendingProviderErrorCode = null;
        message.PendingProviderMessageId = null;
    }

    /// <summary>
    /// The provider's opt-out code (Twilio 21610) reported for an SMS: a CRM OptOut of the recipient, as on the send path. Shared by every
    /// callback path that records a failure (after Sent, and a late failure of a send given up on: fix round 1, M3).
    /// </summary>
    internal async Task ProviderOptOutIfReportedAsync(PlatformDbContext db, Message message, string? errorCode, CancellationToken ct)
    {
        if (errorCode != Twilio.TwilioSmsProvider.OptedOutCode || message.ToAddress is not { } point)
            return;
        var conversation = await db.Set<Conversation>().AsNoTracking()
            .Where(c => c.Id == message.ConversationId).Select(c => new { c.CustomerId, c.Channel }).SingleOrDefaultAsync(ct);
        if (conversation is { Channel: ContactChannel.Sms })
            await revocations.ProviderOptOutAsync(db, conversation.CustomerId, ContactChannel.Sms, point, ProviderOptOutSource,
                $"{errorCode};message:{message.Id}", ct);
    }

    /// <summary>
    /// Plan 4 Task 11 (spec 7.4): an email opt-out the provider reported for <paramref name="message"/> (SendGrid <c>spamreport</c>,
    /// <c>unsubscribe</c>, <c>group_unsubscribe</c>), recorded as Twilio's provider opt-out is (R2): <c>InboundInitiated</c>, <c>Source</c>
    /// <paramref name="source"/>, evidence <c>{event};message:{id}</c>, the point's Open flag Confirmed and automated cadence steps Paused
    /// (<see cref="RevocationService.ProviderOptOutAsync"/>). In the caller's open transaction. False when the message is not an email with a
    /// recipient.
    /// </summary>
    internal async Task<bool> ProviderEmailOptOutAsync(PlatformDbContext db, Message message, string source, string eventName, CancellationToken ct)
    {
        if (message.ToAddress is not { } point)
            return false;
        var conversation = await db.Set<Conversation>().AsNoTracking()
            .Where(c => c.Id == message.ConversationId).Select(c => new { c.CustomerId, c.Channel }).SingleOrDefaultAsync(ct);
        if (conversation is not { Channel: ContactChannel.Email })
            return false;
        await revocations.ProviderOptOutAsync(db, conversation.CustomerId, ContactChannel.Email, point, source, $"{eventName};message:{message.Id}", ct);
        return true;
    }

    internal static string? CutCode(string? code) =>
        code is { Length: > 0 } c ? c.Length > Message.MaxProviderFailureCodeLength ? c[..Message.MaxProviderFailureCodeLength] : c : null;

    private async Task<(SendClaim? Claim, SendOutcome Outcome)> ClaimCoreAsync(
        PlatformDbContext db, Func<PlatformDbContext> openContext, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Sending a message needs a tenant context.");
        RequireNoTransaction(db);
        return await LeadTransaction.RunAsync<(SendClaim?, SendOutcome)>(db, async token =>
        {
            var message = await LockAsync(db, messageId, token);
            if (message is null || message.Direction != Direction.Outbound || message.DeliveryStatus != DeliveryStatus.Queued)
            {
                LogSkipped(logger, messageId);
                return (null, SendOutcome.Skipped);
            }

            var conversation = await db.Set<Conversation>().SingleOrDefaultAsync(c => c.Id == message.ConversationId, token);
            var now = time.GetUtcNow().UtcDateTime;
            if (conversation is not { RooftopId: { } rooftopId } || message.ToAddress is null || message.FromAddress is null
                || conversation.Channel is not (ContactChannel.Sms or ContactChannel.Email))
            {
                Fail(db, message, conversation, conversation?.Channel, "message-incomplete", now);
                return (null, SendOutcome.Failed);
            }

            var channel = conversation.Channel;
            // Plan 4 Task 6: the sending gate and the provider connection, before consent (a closed gate fails the message whatever else holds).
            ProviderResolution.Ready ready;
            // Plan 4 Task 12: a Transactional SMS may be the rooftop's onboarding test text, which the gate lets through before the channel is live.
            // Task 13: likewise a Transactional email may be the group's onboarding test email.
            var testCandidate = message.Purpose == MessagePurpose.Transactional;
            switch (await ResolveAsync(db, tenantId, rooftopId, channel, message.Id, testCandidate, token))
            {
                case ProviderResolution.Ready r:
                    ready = r;
                    break;
                case ProviderResolution.Blocked blocked:
                    // User decision Q1, fix round 1 (I1): a campaign message the gate fails here gives its recipient back to the campaign (same
                    // transaction; the provider was never called), which sends to them when the gate reopens. Only gate reasons: the allowance,
                    // undeliverable, consent and provider failures below keep their final outcome.
                    if (message.Purpose == MessagePurpose.Marketing
                        && await CampaignRelease.ReleaseAsync(db, message.Id, blocked.Reason, now, logger, token))
                    {
                        Fail(db, message, conversation, channel, blocked.Reason, now,
                            $"{channel} message {message.Id} was not sent: {blocked.Reason}. The campaign will send to this customer again when sending reopens.");
                        return (null, SendOutcome.Failed);
                    }

                    Fail(db, message, conversation, channel, blocked.Reason, now);
                    return (null, SendOutcome.Failed);
                default:
                    throw new InvalidOperationException("Unknown provider resolution.");
            }

            // Plan 4 Task 7 (spec 7.6): the allowance, once the gate is open. Never resent: a blocked message is failed with a note.
            var providerChannel = channel == ContactChannel.Sms ? ProviderChannel.Sms : ProviderChannel.Email;
            if (await allowance.CheckAsync(db, tenantId, rooftopId, providerChannel, message.Purpose, isSystem: false, now, token) is { } overAllowance)
            {
                Fail(db, message, conversation, channel, overAllowance, now);
                return (null, SendOutcome.Failed);
            }

            var purpose = message.Purpose ?? MessagePurpose.Automated;
            var snapshot = await settings.GetAsync(tenantId, token);
            var zone = RooftopClock.Zone(snapshot, tenantId, rooftopId);
            var window = QuietHoursWindow.Resolve(snapshot, rooftopId, logger);
            var (decision, capturedBy) = await MessageService.DecideAsync(
                db, tenantId, rooftopId, channel, message.ToAddress, purpose, now, window, zone, token);
            // Plan 4 Task 9 (spec 7.1): an allowed SMS may be queued by the provider only until the recipient's quiet hours begin (strictest
            // zone). Less than MinValidityPeriod left: deferred to the next opening like a send inside quiet hours.
            int? validity = null;
            if (decision is ConsentDecision.Allowed && channel == ContactChannel.Sms)
            {
                var zones = QuietHours.CandidateZones(message.ToAddress, zone);
                var left = QuietHours.TimeUntilClose(now, window, zones) ?? TimeSpan.Zero;
                if (left < SendOptions.MinValidityPeriod)
                {
                    LogValidityTooShort(logger, message.Id, (int)left.TotalSeconds);
                    decision = QuietHours.EarliestAllowed(now + left, window, zones) is { } next && next > now
                        ? new ConsentDecision.Deferred(next)
                        : new ConsentDecision.Denied(ConsentPolicy.NoCommonWindow);
                }
                else
                    validity = (int)Math.Floor(left.TotalSeconds);
            }

            switch (decision)
            {
                case ConsentDecision.Denied denied:
                    Fail(db, message, conversation, channel, denied.Reason, now);
                    return (null, SendOutcome.Failed);
            }

            // User decision 5 (review fix round 1, M4): an email to the customer's point flagged undeliverable (a hard bounce) fails here, for
            // every purpose (SendGrid would drop it anyway). After consent's denial (an opted-out recipient is reported as opted out, as at
            // queue) and before its deferral (an automated email in quiet hours fails now instead of being deferred to the next window).
            if (channel == ContactChannel.Email && await UndeliverableEmails.IsFlaggedAsync(db, conversation.CustomerId, message.ToAddress, token))
            {
                Fail(db, message, conversation, channel, UndeliverableEmails.SendDeniedReason, now);
                return (null, SendOutcome.Failed);
            }

            switch (decision)
            {
                case ConsentDecision.Deferred deferred when purpose is MessagePurpose.Automated or MessagePurpose.Marketing:
                    await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageSendJob, message.Id, deferred.NotBeforeUtc, token);
                    LogDeferred(logger, channel, message.Id, deferred.NotBeforeUtc);
                    return (null, SendOutcome.Deferred);
                case ConsentDecision.Deferred:
                    Fail(db, message, conversation, channel, MessageService.QuietHoursReason, now);
                    return (null, SendOutcome.Failed);
            }

            // I3: a set-based, forward-only UPDATE (not the tracked entity), so an inbound reply touching the thread never conflicts with this
            // send. The first response waits for the Sent outcome (fix round 1, I2).
            await Conversations.TouchAsync(db, conversation.Id, now, token);

            message.DeliveryStatus = DeliveryStatus.Sending;
            message.SendAttempt++;
            message.SendingStartedAt = now;
            message.SendLeaseUntil = now + options.LeaseDuration;
            message.BodyHash = SHA256.HashData(Encoding.UTF8.GetBytes(message.Body));
            // Plan 4 Task 8 (R12): which kind of consent qualified an automated or marketing SMS (null otherwise), for the kill switch.
            message.ConsentCapturedBy = capturedBy;
            // The resolved sender (the rooftop's ProviderSender, or the Plan 3 InboundAddress on the Logging provider) is what the provider
            // sends from, so the reaper's lookup matches it.
            message.FromAddress = ready.FromAddress;
            // Fix round 1 (I2): the connection the provider is called on, so the reaper looks the send up on it (null: Logging).
            message.ConnectionId = ready.Connection.ConnectionId == Guid.Empty ? null : ready.Connection.ConnectionId;
            // Task 2: the reaper settles the claim if no outcome is recorded by the lease end (committed with the claim).
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageReapJob, message.Id, message.SendLeaseUntil.Value, token);
            LogClaimed(logger, channel, message.Id, message.SendAttempt);
            // Plan 4 Task 11 (spec 7.8): an email goes out with the rooftop's name and replies to its crm inbound address.
            string? fromName = null, replyTo = null;
            if (channel == ContactChannel.Email)
            {
                fromName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == rooftopId).Select(r => r.Name).SingleOrDefaultAsync(token);
                replyTo = await MessageService.SenderAddressAsync(db, rooftopId, ContactChannel.Email, token);
            }

            var claim = new SendClaim(
                message.Id, message.SendAttempt, channel, message.FromAddress, message.ToAddress, message.Subject, message.Body,
                channel == ContactChannel.Email ? MessageService.EmailHeaders(message) : null, message.SendLeaseUntil.Value)
            {
                ValidityPeriodSeconds = validity,
                FromName = fromName,
                ReplyTo = replyTo,
                OpenContext = openContext,
                Connection = ready.Connection,
                Sms = ready.Sms,
                Email = ready.Email,
            };
            return (claim, SendOutcome.Sent);
        }, ct);
    }

    /// <summary>
    /// The gate and provider for the claim. A host misconfiguration (fix round 1, M3) is logged at Error with the message id and the provider
    /// or setting name (never a value) and rethrown: the claim rolls back, the message stays Queued and the host retries (and parks it).
    /// </summary>
    private async Task<ProviderResolution> ResolveAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, Guid messageId, bool onboardingTestCandidate, CancellationToken ct)
    {
        try
        {
            return await providers.ResolveAsync(db, tenantId, rooftopId, channel, false, onboardingTestCandidate ? messageId : null, ct);
        }
        catch (MessagingProviderConfigurationException e)
        {
            LogMisconfigured(logger, messageId, e.Provider, e.Setting ?? "(adapter)");
            throw;
        }
    }

    internal static Task<Message?> LockAsync(PlatformDbContext db, Guid messageId, CancellationToken ct) =>
        db.Set<Message>().FromSql($"SELECT * FROM crm.Message WITH (UPDLOCK, ROWLOCK) WHERE Id = {messageId}").SingleOrDefaultAsync(ct);

    private static void RequireNoTransaction(PlatformDbContext db)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "The send's claim and outcome commit in transactions of their own: use a context with no transaction open (CreateSibling).");
    }

    /// <summary>
    /// Fails the message in the caller's transaction: <see cref="DeliveryStatus.Failed"/>, lease cleared, and (when the conversation is
    /// known) one system timeline note: <paramref name="note"/>, or by default "{channel} message {id} was not sent: {reason}.".
    /// </summary>
    internal void Fail(
        PlatformDbContext db, Message message, Conversation? conversation, ContactChannel? channel, string reason, DateTime now, string? note = null)
    {
        message.DeliveryStatus = DeliveryStatus.Failed;
        message.SendLeaseUntil = null;
        if (conversation is not null)
        {
            db.Add(new Activity
            {
                // A system note: no Direction (R34), so it is never counted as contact with the customer.
                TenantId = message.TenantId, CustomerId = conversation.CustomerId, LeadId = message.LeadId, Kind = ActivityKind.Note, Direction = null,
                Outcome = MessageService.FailedOutcome, Body = note ?? $"{channel?.ToString() ?? "Outbound"} message {message.Id} was not sent: {reason}.",
                OccurredAt = now,
            });
        }

        LogFailed(logger, message.Id, reason);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Message {MessageId} cannot be sent: provider {Provider} is misconfigured on this host (missing {Missing}); left Queued for a retry.")]
    private static partial void LogMisconfigured(ILogger logger, Guid messageId, DealerPlatform.Data.Integration.ProviderKind provider, string missing);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} attempt {Attempt}: the call reported {Kind} ({Code}), but a status callback already proved acceptance; settled as Sent.")]
    private static partial void LogProvenDespiteFailure(ILogger logger, Guid messageId, int attempt, ProviderFailureKind kind, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} was reported failed by the provider after it was accepted ({Code}).")]
    private static partial void LogFailedAfterSent(ILogger logger, Guid messageId, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId}: a pending provider status carried another provider id than the send's; dropped.")]
    private static partial void LogPendingMismatch(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} attempt {Attempt}: too little of the claim's lease is left to call the provider; queued again.")]
    private static partial void LogLeaseTooShort(ILogger logger, Guid messageId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "SMS message {MessageId}: only {Seconds} s left before quiet hours; not handed to the provider now.")]
    private static partial void LogValidityTooShort(ILogger logger, Guid messageId, int seconds);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Message {MessageId} is not a queued outbound message; nothing to send.")]
    private static partial void LogSkipped(ILogger logger, Guid messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "{Channel} message {MessageId} deferred by quiet hours until {NotBeforeUtc:O}.")]
    private static partial void LogDeferred(ILogger logger, ContactChannel channel, Guid messageId, DateTime notBeforeUtc);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Claimed {Channel} message {MessageId} for send attempt {Attempt}.")]
    private static partial void LogClaimed(ILogger logger, ContactChannel channel, Guid messageId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} was not sent: {Reason}.")]
    private static partial void LogFailed(ILogger logger, Guid messageId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} attempt {Attempt} hit a transient provider failure ({Code}); queued again for a retry.")]
    private static partial void LogRequeued(ILogger logger, Guid messageId, int attempt, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Outcome of message {MessageId} attempt {Attempt} ignored: the message is no longer Sending with that attempt.")]
    private static partial void LogStaleOutcome(ILogger logger, Guid messageId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} attempt {Attempt}: the provider call ended with {ExceptionType}; the outcome is unknown and the message stays Sending.")]
    private static partial void LogOutcomeUnknown(ILogger logger, Guid messageId, int attempt, string exceptionType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Message {MessageId} attempt {Attempt} refused by the provider: {Kind} ({Code}).")]
    private static partial void LogProviderRefused(ILogger logger, Guid messageId, int attempt, ProviderFailureKind kind, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent message {MessageId} (attempt {Attempt}); first response recorded on {LeadCount} lead(s).")]
    private static partial void LogSent(ILogger logger, Guid messageId, int attempt, int leadCount);
}
