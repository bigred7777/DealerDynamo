using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// The two-phase send of one queued outbound message (Plan 4 Task 1, spec 7.1): claim, provider call, outcome. Replaces the Plan 3 send
/// that called the provider inside the host's transaction (a provider success followed by a failed commit resent the message). Stateless
/// (singleton). Logs ids, channels, attempts, kinds and code slugs only: never a body, subject, address, number or name.
/// <list type="number">
/// <item><b>Claim</b> (<see cref="ClaimAsync"/>): one short transaction of its own, committed before the provider is called. Everything
/// Plan 3 did before the provider call happens here, unchanged: the status guard (the row read with UPDLOCK; only <c>Outbound</c> +
/// <c>Queued</c> is claimed, so a redelivery of a message already Sending, Sent or Failed is skipped), the consent and quiet-hours
/// decision (Denied → Failed plus a timeline note; Deferred → <c>crm.message.send</c> rescheduled for Automated/Marketing, Failed with
/// <see cref="MessageService.QuietHoursReason"/> for manual messages), the conversation's <c>LastMessageAt</c> (I3: set-based,
/// forward-only) and, for Conversational/Transactional messages with <c>CountsAsResponse</c>, the leads' first response. Then the
/// message becomes <see cref="DeliveryStatus.Sending"/>: <c>SendAttempt</c> + 1, <c>SendingStartedAt</c> = now, <c>SendLeaseUntil</c> =
/// now + <see cref="SendOptions.LeaseDuration"/>, <c>BodyHash</c> = SHA-256 of the body.</item>
/// <item><b>Provider call</b> (<see cref="SendClaimedAsync"/>) with no transaction open on the claim's context. A
/// <see cref="ProviderSendException"/> carries its kind; any other exception is <see cref="ProviderFailureKind.Transient"/>. A cancelled
/// call (host shutdown or run budget) leaves the message Sending: the outcome is unknown, so it is never resent automatically.</item>
/// <item><b>Outcome</b> (<see cref="RecordOutcomeAsync"/>): a second transaction of its own, applied only while the message is still
/// Sending with the same attempt. Accepted → Sent (provider id, <c>SentAt</c>); Transient → Queued again (attempt kept), and the exception
/// is rethrown so the consumer or job host retries; Permanent/Expired → Failed plus a note carrying the code; OptedOut → Failed plus a note,
/// and a CRM OptOut (<see cref="ProviderOptOutSource"/>) through <see cref="RevocationService.ProviderOptOutAsync"/>.</item>
/// </list>
/// A failure between the provider call and the outcome's commit leaves the message Sending until its lease ends; it is never sent again
/// by a redelivery (the claim only accepts Queued). Resolving such messages is the reaper's job (Task 2).
/// </summary>
public partial class MessageSender(
    ITenantSettingsCache settings, IEmailProvider email, ISmsProvider sms, RevocationService revocations, SendOptions options,
    TimeProvider time, ILogger<MessageSender> logger)
{
    /// <summary>The <c>ContactConsent.Source</c> of an opt-out a provider reported (<see cref="ProviderFailureKind.OptedOut"/>).</summary>
    public const string ProviderOptOutSource = "provider-optout";

    /// <summary>The code given to an exception a provider threw without classifying it (treated as Transient).</summary>
    public const string UnclassifiedCode = "provider-unclassified";

    /// <summary>
    /// Sends one queued message: claims it on a new context (<see cref="PlatformDbContext.CreateSibling"/> of <paramref name="db"/>, so the
    /// claim commits on its own even while a host transaction is open on <paramref name="db"/>; nothing is written through
    /// <paramref name="db"/> itself), then <see cref="SendClaimedAsync"/>. Returns what the claim decided when nothing was claimed.
    /// </summary>
    public async Task<SendOutcome> SendAsync(PlatformDbContext db, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        SendClaim? claim;
        SendOutcome outcome;
        await using (var claimDb = db.CreateSibling())
            (claim, outcome) = await ClaimCoreAsync(claimDb, messageId, ct);
        return claim is null ? outcome : await SendClaimedAsync(claim, ct);
    }

    /// <summary>
    /// Claims the message in a transaction of its own on <paramref name="db"/> (which must have none open) and commits; see
    /// <see cref="MessageSender"/>. Null when nothing was claimed: the message is not Queued (skipped), was failed (denied, quiet hours for a
    /// manual message, incomplete) or was deferred. A deadlock victim is run again (<see cref="LeadTransaction"/>).
    /// </summary>
    public async Task<SendClaim?> ClaimAsync(PlatformDbContext db, Guid messageId, CancellationToken ct) =>
        (await ClaimCoreAsync(db, messageId, ct)).Claim;

    /// <summary>
    /// Calls the provider for <paramref name="claim"/> (no transaction open), then records the outcome on a new context with
    /// <see cref="RecordOutcomeAsync"/>. Once the provider has answered, the outcome is recorded even if <paramref name="ct"/> is cancelled.
    /// A Transient failure that was recorded (message Queued again) is rethrown, so the host retries the message.
    /// </summary>
    public async Task<SendOutcome> SendClaimedAsync(SendClaim claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ProviderSendResult? result = null;
        ProviderSendException? failure = null;
        ExceptionDispatchInfo? thrown = null;
        try
        {
            result = claim.Channel == ContactChannel.Sms
                ? await sms.SendAsync(new OutboundSms(claim.MessageId, claim.From, claim.To, claim.Body), ct)
                : await email.SendAsync(new OutboundEmail(claim.MessageId, claim.From, claim.To, claim.Subject, claim.Body, claim.Headers), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down or out of run budget mid-call: the provider may or may not have accepted it. The message stays Sending.
            LogOutcomeUnknown(logger, claim.Channel, claim.MessageId, claim.Attempt);
            throw;
        }
        catch (ProviderSendException e)
        {
            failure = e;
            thrown = ExceptionDispatchInfo.Capture(e);
        }
        catch (Exception e)
        {
            failure = new ProviderSendException(ProviderFailureKind.Transient, UnclassifiedCode, e);
            thrown = ExceptionDispatchInfo.Capture(e);
        }

        SendOutcome outcome;
        await using (var db = claim.OpenContext())
            outcome = await RecordOutcomeAsync(db, claim.MessageId, claim.Attempt, result, failure, CancellationToken.None);
        if (outcome == SendOutcome.Requeued)
            thrown!.Throw();
        if (outcome == SendOutcome.Sent)
            LogSent(logger, claim.Channel, claim.MessageId, claim.FirstResponses);
        return outcome;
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
            if (result is not null)
            {
                var providerId = result.ProviderMessageId;
                message.ProviderMessageId = providerId.Length > 200 ? providerId[..200] : providerId;
                message.DeliveryStatus = DeliveryStatus.Sent;
                message.SentAt = now;
                return SendOutcome.Sent;
            }

            if (failure!.Kind == ProviderFailureKind.Transient)
            {
                // The attempt number stays: the next claim takes the next one, so a late outcome of this attempt stays stale.
                message.DeliveryStatus = DeliveryStatus.Queued;
                message.SendingStartedAt = null;
                LogRequeued(logger, messageId, attempt, failure.Code);
                return SendOutcome.Requeued;
            }

            var conversation = await db.Set<Conversation>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.ConversationId, token);
            var reason = failure.Kind switch
            {
                ProviderFailureKind.OptedOut => $"{ProviderOptOutSource} ({failure.Code})",
                ProviderFailureKind.Expired => $"expired ({failure.Code})",
                _ => failure.Code,
            };
            Fail(db, message, conversation, conversation?.Channel, reason, now);
            if (failure.Kind == ProviderFailureKind.OptedOut && conversation is { Channel: ContactChannel.Sms or ContactChannel.Email }
                && message.ToAddress is { } point)
                await revocations.ProviderOptOutAsync(db, conversation.CustomerId, conversation.Channel, point, ProviderOptOutSource,
                    $"{failure.Code};message:{message.Id:N}", token);
            return SendOutcome.Failed;
        }, ct);
    }

    private async Task<(SendClaim? Claim, SendOutcome Outcome)> ClaimCoreAsync(PlatformDbContext db, Guid messageId, CancellationToken ct)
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
            var purpose = message.Purpose ?? MessagePurpose.Automated;
            var snapshot = await settings.GetAsync(tenantId, token);
            var zone = RooftopClock.Zone(snapshot, tenantId, rooftopId);
            var decision = await MessageService.DecideAsync(
                db, channel, message.ToAddress, purpose, now, QuietHoursWindow.Resolve(snapshot, rooftopId, logger), zone, token);
            switch (decision)
            {
                case ConsentDecision.Denied denied:
                    Fail(db, message, conversation, channel, denied.Reason, now);
                    return (null, SendOutcome.Failed);
                case ConsentDecision.Deferred deferred when purpose is MessagePurpose.Automated or MessagePurpose.Marketing:
                    await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.MessageSendJob, message.Id, deferred.NotBeforeUtc, token);
                    LogDeferred(logger, channel, message.Id, deferred.NotBeforeUtc);
                    return (null, SendOutcome.Deferred);
                case ConsentDecision.Deferred:
                    Fail(db, message, conversation, channel, MessageService.QuietHoursReason, now);
                    return (null, SendOutcome.Failed);
            }

            // Plan 3 I2, now committed with the claim: these side effects are written before the provider call. I3: a set-based,
            // forward-only UPDATE (not the tracked entity), so an inbound reply touching the thread never conflicts with this send.
            await Conversations.TouchAsync(db, conversation.Id, now, token);
            var answered = 0;
            // Task 15 fix round 1: a message queued with CountsAsResponse = false (an appointment reminder) is never a response.
            if (purpose is MessagePurpose.Conversational or MessagePurpose.Transactional && message.CountsAsResponse)
            {
                List<Guid> leads = message.LeadId is { } leadId
                    ? [leadId]
                    : await db.Set<Lead>()
                        .Where(l => l.CustomerId == conversation.CustomerId && l.RooftopId == rooftopId && l.FirstResponseAt == null
                            && (l.Status == LeadStatus.New || l.Status == LeadStatus.Working))
                        .Select(l => l.Id).ToListAsync(token);
                var jobs = new SqlJobScheduler(db);
                foreach (var id in leads)
                {
                    if (await LeadService.RecordFirstResponseAsync(db, jobs, id, now, now, token))
                        answered++;
                }
            }

            message.DeliveryStatus = DeliveryStatus.Sending;
            message.SendAttempt++;
            message.SendingStartedAt = now;
            message.SendLeaseUntil = now + options.LeaseDuration;
            message.BodyHash = SHA256.HashData(Encoding.UTF8.GetBytes(message.Body));
            LogClaimed(logger, channel, message.Id, message.SendAttempt);
            var claim = new SendClaim(
                message.Id, message.SendAttempt, channel, message.FromAddress, message.ToAddress, message.Subject, message.Body,
                channel == ContactChannel.Email ? MessageService.EmailHeaders(message) : null, message.SendLeaseUntil.Value)
            {
                OpenContext = db.CreateSibling,
                FirstResponses = answered,
            };
            return (claim, SendOutcome.Sent);
        }, ct);
    }

    private static Task<Message?> LockAsync(PlatformDbContext db, Guid messageId, CancellationToken ct) =>
        db.Set<Message>().FromSql($"SELECT * FROM crm.Message WITH (UPDLOCK, ROWLOCK) WHERE Id = {messageId}").SingleOrDefaultAsync(ct);

    private static void RequireNoTransaction(PlatformDbContext db)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException(
                "The send's claim and outcome commit in transactions of their own: use a context with no transaction open (CreateSibling).");
    }

    private void Fail(PlatformDbContext db, Message message, Conversation? conversation, ContactChannel? channel, string reason, DateTime now)
    {
        message.DeliveryStatus = DeliveryStatus.Failed;
        if (conversation is not null)
        {
            db.Add(new Activity
            {
                // A system note: no Direction (R34), so it is never counted as contact with the customer.
                TenantId = message.TenantId, CustomerId = conversation.CustomerId, LeadId = message.LeadId, Kind = ActivityKind.Note, Direction = null,
                Outcome = MessageService.FailedOutcome, Body = $"{channel?.ToString() ?? "Outbound"} message {message.Id} was not sent: {reason}.",
                OccurredAt = now,
            });
        }

        LogFailed(logger, message.Id, reason);
    }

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

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Channel} message {MessageId} attempt {Attempt}: the provider call was cancelled; the outcome is unknown and the message stays Sending.")]
    private static partial void LogOutcomeUnknown(ILogger logger, ContactChannel channel, Guid messageId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sent {Channel} message {MessageId}; first response recorded on {LeadCount} lead(s).")]
    private static partial void LogSent(ILogger logger, ContactChannel channel, Guid messageId, int leadCount);
}
