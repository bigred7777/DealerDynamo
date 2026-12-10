using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>
/// Job <see cref="CrmEvents.MessageReapJob"/> (Plan 4 Task 2, spec 7.1): settles a send left Sending past its lease, whose provider
/// outcome is unknown. The refId is the claimed row's id: a <c>crm.Message</c> or a <c>crm.SystemSmsRequest</c> (one job kind for both;
/// the handler looks for the id in <c>crm.Message</c> first, then in <c>crm.SystemSmsRequest</c>; ids are GUIDs, so they never collide).
/// Scheduled by each claim for its lease end and cancelled by a recorded outcome; idempotent (only the attempt it read is settled).
/// <list type="number">
/// <item><b>Already settled</b> (no longer Sending: an outcome, a status callback or an earlier reaper run applied) → nothing.</item>
/// <item><b>Lease not over</b> → rescheduled for the lease end. A Sending row with no lease has an expired one (from its claim time),
/// so it is never pushed forward.</item>
/// <item><b>Early callback</b> (Plan 4 Task 9): a status callback that arrived before the outcome left the provider's id on the row
/// (<c>PendingProviderMessageId</c>): that counts as Found without a lookup, and the pending status is applied after the Sent transition.</item>
/// <item><b>Lookup</b> (outside any lock) on the claim's connection (fix round 1, I2): the row's <c>ConnectionId</c> is loaded whatever its
/// status (only a lookup) and rebuilt into a <see cref="ProviderConnectionContext"/>, and its provider's adapter
/// (<see cref="MessagingProviderAdapters"/>) is asked; no <c>ConnectionId</c> means the Logging provider with
/// <see cref="ProviderConnectionContext.None"/>. A connection row that is gone, or a provider with no adapter on this host, answers Unknown
/// (never NotFound, so never a resend):
/// sender, recipient, the claim's body hash and the window <c>SendingStartedAt − 5 min</c> (T6) to <c>SendLeaseUntil + LookupGrace</c>. An
/// exception is Unknown. Final fix wave (T3): a Found provider id already stored on another message or system text is Unknown (never two rows
/// settled with one provider message).</item>
/// <item><b>Settle</b> (a transaction of its own on a sibling context, the row re-read with UPDLOCK; skipped if it is no longer Sending with
/// the same attempt):
/// <list type="bullet">
/// <item>Found → Sent with the provider's id (a message through <see cref="MessageSender.MarkSentAsync"/>, so its first response is recorded
/// with the claim's time; a system text through <see cref="SystemSmsSender.MarkSentAsync"/>). Either way the send is metered there, once
/// (Plan 4 Task 7), its units computed from the body.</item>
/// <item>NotFound from an SMS lookup once now &gt; <c>SendLeaseUntil + LookupGrace</c> → the message goes back to Queued (resend allowed;
/// the next claim takes the next attempt) with <see cref="CrmEvents.MessageSendJob"/> due now, unless it has had
/// <see cref="SendOptions.MaxAttempts"/> attempts: then Failed (<see cref="MessageSender.AttemptsExhaustedReason"/>) with one note. An
/// email's NotFound is unreliable (spec 7.1) and counts as Unknown. A system text is never resent (ruling): Failed, as below.</item>
/// <item>Final fix wave (T1): a status callback that proved acceptance meanwhile (<c>PendingProviderMessageId</c> on the locked row) settles
/// it as Sent with that id, whatever the lookup said: never requeued or failed.</item>
/// <item>Unknown (or NotFound within the grace) → wait: the job is rescheduled a minute later, on this run's transaction. Once the grace
/// is over: Failed with <see cref="MessageSender.UnknownOutcomeReason"/> and, for a message, one timeline note. Never resent.</item>
/// </list></item>
/// </list>
/// Logs ids, attempts and result kinds only. Scoped.
/// </summary>
public sealed partial class SendReaperJobHandler(
    MessageSender messages, SystemSmsSender systemTexts, MessagingProviderAdapters adapters, SendOptions options, TimeProvider time,
    ILogger<SendReaperJobHandler> logger) : IScheduledJobHandler
{
    /// <summary>How long the reaper waits between lookups within the grace.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    /// <summary>How far before the claim the lookup window starts (clock skew between us and the provider; final fix wave T6: 5 minutes).</summary>
    public static readonly TimeSpan WindowSlack = TimeSpan.FromMinutes(5);

    public string Kind => CrmEvents.MessageReapJob;

    private enum Verdict { Wait, Sent, Requeue, Fail }

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        if (await TryMessageAsync(job.RefId, db, ct) || await TrySystemTextAsync(job.RefId, db, ct))
            return;
        LogGone(logger, job.RefId);
    }

    // ------------------------------------------------------------------ messages

    private async Task<bool> TryMessageAsync(Guid id, PlatformDbContext db, CancellationToken ct)
    {
        var m = await db.Set<Message>().AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.DeliveryStatus, x.SendAttempt, x.SendingStartedAt, x.SendLeaseUntil, x.FromAddress, x.ToAddress, x.BodyHash, x.Body, x.ConnectionId,
                x.PendingProviderMessageId,
                Channel = db.Set<Conversation>().Where(c => c.Id == x.ConversationId).Select(c => (ContactChannel?)c.Channel).FirstOrDefault(),
            })
            .SingleOrDefaultAsync(ct);
        if (m is null)
            return false;
        if (m.DeliveryStatus != DeliveryStatus.Sending)
        {
            LogSettled(logger, id);
            return true;
        }

        var now = time.GetUtcNow().UtcDateTime;
        // M7: no lease means an expired one (at the claim's time; with no claim time at all, long ago), never pushed forward.
        var lease = m.SendLeaseUntil ?? m.SendingStartedAt ?? DateTime.MinValue;
        if (now < lease)
        {
            await new SqlJobScheduler(db).ScheduleAsync(Kind, id, lease, ct);
            return true;
        }

        var deadline = lease + options.LookupGrace;
        SendLookupResult result = new SendLookupResult.Unknown();
        if (m.PendingProviderMessageId is { Length: > 0 } pendingId)
        {
            // Plan 4 Task 9 (spec 7.1: wait for the callback first): a status callback already proved the provider accepted it.
            result = new SendLookupResult.Found(pendingId);
        }
        else if (m.SendingStartedAt is { } started && m.FromAddress is not null && m.ToAddress is not null
            && m.Channel is ContactChannel.Sms or ContactChannel.Email)
        {
            var lookup = new SendLookup(id, m.FromAddress, m.ToAddress, m.BodyHash ?? SHA256.HashData(Encoding.UTF8.GetBytes(m.Body)),
                Utc(started - WindowSlack), Utc(deadline));
            result = await LookupAsync(db, m.ConnectionId, m.Channel.Value, lookup, ct);
            result = await RejectClaimedElsewhereAsync(db, id, result, ct);
        }

        // M2 (spec 7.1): only an SMS lookup's NotFound is reliable; an email's NotFound counts as Unknown.
        var verdict = Decide(result, now > deadline, requeueAllowed: m.Channel == ContactChannel.Sms);
        if (verdict == Verdict.Wait)
        {
            await new SqlJobScheduler(db).ScheduleAsync(Kind, id, now + Interval, ct);
            LogWaiting(logger, id, m.SendAttempt, result.GetType().Name);
            return true;
        }

        await using var settleDb = db.CreateSibling();
        await LeadTransaction.RunAsync(settleDb, async token =>
        {
            var message = await MessageSender.LockAsync(settleDb, id, token);
            if (message is null || message.DeliveryStatus != DeliveryStatus.Sending || message.SendAttempt != m.SendAttempt)
            {
                LogSettled(logger, id);
                return false;
            }

            // T1: a status callback that proved acceptance after the read above (its provider id now on the locked row) wins: Sent.
            var settle = verdict;
            var providerId = (result as SendLookupResult.Found)?.ProviderMessageId;
            if (settle != Verdict.Sent && message.PendingProviderMessageId is { Length: > 0 } proven)
                (settle, providerId) = (Verdict.Sent, proven);
            switch (settle)
            {
                case Verdict.Sent:
                    await messages.MarkSentAsync(settleDb, message, providerId!, now, null, null, token);
                    await messages.ApplyPendingAsync(settleDb, message, token);
                    break;
                case Verdict.Requeue when message.SendAttempt >= options.MaxAttempts:
                    // M3: no more attempts: failed instead of resent.
                    var exhausted = await settleDb.Set<Conversation>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.ConversationId, token);
                    messages.Fail(settleDb, message, exhausted, exhausted?.Channel, MessageSender.AttemptsExhaustedReason, now);
                    break;
                case Verdict.Requeue:
                    message.DeliveryStatus = DeliveryStatus.Queued;
                    message.SendingStartedAt = null;
                    message.SendLeaseUntil = null;
                    MessageSender.ClearPending(message);
                    await new SqlJobScheduler(settleDb).ScheduleAsync(CrmEvents.MessageSendJob, id, now, token);
                    break;
                default:
                    var conversation = await settleDb.Set<Conversation>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == message.ConversationId, token);
                    var channel = conversation?.Channel;
                    messages.Fail(settleDb, message, conversation, channel, MessageSender.UnknownOutcomeReason, now,
                        $"{channel?.ToString() ?? "Outbound"} message {message.Id} may or may not have reached the provider; it will not be resent " +
                        $"automatically: {MessageSender.UnknownOutcomeReason}.");
                    break;
            }

            LogReaped(logger, id, m.SendAttempt, settle.ToString());
            return true;
        }, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Final fix wave (T3): a lookup's Found whose provider id is already stored on another message or system text is Unknown: a provider
    /// message settles at most one row (a reused id would meter it twice and could mark the wrong send Sent).
    /// </summary>
    private async Task<SendLookupResult> RejectClaimedElsewhereAsync(PlatformDbContext db, Guid id, SendLookupResult result, CancellationToken ct)
    {
        if (result is not SendLookupResult.Found { ProviderMessageId: var sid })
            return result;
        if (await db.Set<Message>().AnyAsync(x => x.ProviderMessageId == sid && x.Id != id, ct)
            || await db.Set<SystemSmsRequest>().AnyAsync(x => x.OutboundProviderMessageId == sid && x.Id != id, ct))
        {
            LogClaimedElsewhere(logger, id);
            return new SendLookupResult.Unknown();
        }
        return result;
    }

    // ------------------------------------------------------------------ system texts

    private async Task<bool> TrySystemTextAsync(Guid id, PlatformDbContext db, CancellationToken ct)
    {
        var r = await db.Set<SystemSmsRequest>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (r is null)
            return false;
        if (!SystemSmsSender.IsSending(r))
        {
            LogSettled(logger, id);
            return true;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var started = r.SendingStartedAt!.Value;
        var lease = r.SendLeaseUntil ?? started; // M7: no lease means an expired one.
        if (now < lease)
        {
            await new SqlJobScheduler(db).ScheduleAsync(Kind, id, lease, ct);
            return true;
        }

        var deadline = lease + options.LookupGrace;
        SendLookupResult result = new SendLookupResult.Unknown();
        if (r.PendingProviderMessageId is { Length: > 0 } pendingId)
            result = new SendLookupResult.Found(pendingId);
        else if (r.FromAddress is not null && r.BodyHash is not null)
            result = await RejectClaimedElsewhereAsync(db, id, await LookupAsync(db, r.ConnectionId, ContactChannel.Sms,
                new SendLookup(id, r.FromAddress, r.To, r.BodyHash, Utc(started - WindowSlack), Utc(deadline)), ct), ct);

        // Ruling: a system text is never resent, so NotFound after the grace fails it like Unknown.
        var verdict = Decide(result, now > deadline, requeueAllowed: false);
        if (verdict == Verdict.Wait)
        {
            await new SqlJobScheduler(db).ScheduleAsync(Kind, id, now + Interval, ct);
            LogWaiting(logger, id, r.SendAttempt, result.GetType().Name);
            return true;
        }

        await using var settleDb = db.CreateSibling();
        await LeadTransaction.RunAsync(settleDb, async token =>
        {
            var row = await SystemSmsSender.LockAsync(settleDb, id, token);
            if (row is null || !SystemSmsSender.IsSending(row) || row.SendAttempt != r.SendAttempt)
            {
                LogSettled(logger, id);
                return false;
            }

            // T1 (the system-text equivalent of fix round 1's M1): a callback that proved acceptance meanwhile settles it as Sent.
            var settle = verdict;
            var providerId = (result as SendLookupResult.Found)?.ProviderMessageId;
            if (settle != Verdict.Sent && row.PendingProviderMessageId is { Length: > 0 } proven)
                (settle, providerId) = (Verdict.Sent, proven);
            if (settle == Verdict.Sent)
            {
                await systemTexts.MarkSentAsync(settleDb, row, providerId!, started, null, token);
                await systemTexts.ApplyPendingAsync(settleDb, row, token);
            }
            else
                systemTexts.Fail(row, MessageSender.UnknownOutcomeReason, now);
            LogReaped(logger, id, r.SendAttempt, settle.ToString());
            return true;
        }, CancellationToken.None);
        return true;
    }

    // ------------------------------------------------------------------ shared

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static Verdict Decide(SendLookupResult result, bool graceOver, bool requeueAllowed) => result switch
    {
        SendLookupResult.Found => Verdict.Sent,
        _ when !graceOver => Verdict.Wait,
        SendLookupResult.NotFound when requeueAllowed => Verdict.Requeue,
        _ => Verdict.Fail,
    };

    private async Task<SendLookupResult> LookupAsync(
        PlatformDbContext db, Guid? connectionId, ContactChannel channel, SendLookup request, CancellationToken ct)
    {
        try
        {
            var connection = ProviderConnectionContext.None;
            if (connectionId is { } cid)
            {
                var row = await db.Set<ProviderConnection>().AsNoTracking().Where(c => c.Id == cid)
                    .Select(c => new { c.TenantId, c.Provider, c.SecretVersion, c.ConfigJson, c.Ownership }).SingleOrDefaultAsync(ct);
                if (row is null)
                {
                    LogNoConnection(logger, request.MessageId, cid);
                    return new SendLookupResult.Unknown();
                }

                using var config = System.Text.Json.JsonDocument.Parse(string.IsNullOrWhiteSpace(row.ConfigJson) ? "{}" : row.ConfigJson);
                connection = new ProviderConnectionContext(row.TenantId, cid, row.Provider, row.SecretVersion, config.RootElement.Clone())
                {
                    Ownership = row.Ownership,
                };
            }

            Func<ProviderConnectionContext, SendLookup, CancellationToken, Task<SendLookupResult>>? lookup = channel == ContactChannel.Sms
                ? adapters.Sms(connection.Provider) is { } s ? s.LookupAsync : null
                : adapters.Email(connection.Provider) is { } e ? e.LookupAsync : null;
            if (lookup is null)
            {
                LogNoAdapter(logger, request.MessageId, connection.Provider, channel);
                return new SendLookupResult.Unknown();
            }

            var result = await lookup(connection, request, ct);
            if (result is SendLookupResult.Found { ProviderMessageId: var pid } && string.IsNullOrWhiteSpace(pid))
                return new SendLookupResult.Unknown();
            return result ?? new SendLookupResult.Unknown();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            LogLookupFailed(logger, request.MessageId, e.GetType().Name);
            return new SendLookupResult.Unknown();
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Reaper: {Id} was sent on connection {ConnectionId}, which no longer exists; the lookup is unknown.")]
    private static partial void LogNoConnection(ILogger logger, Guid id, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reaper: {Id} was sent through provider {Provider}, which has no {Channel} adapter on this host; the lookup is unknown.")]
    private static partial void LogNoAdapter(ILogger logger, Guid id, DealerPlatform.Data.Integration.ProviderKind provider, ContactChannel channel);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Reaper: {Id} is no longer Sending (settled); nothing to do.")]
    private static partial void LogSettled(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reaper: {Id} is neither a message nor a system text; dropped.")]
    private static partial void LogGone(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Information, Message = "Reaper: {Id} attempt {Attempt} lookup answered {Result}; waiting.")]
    private static partial void LogWaiting(ILogger logger, Guid id, int attempt, string result);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaper: {Id} attempt {Attempt} settled as {Verdict}.")]
    private static partial void LogReaped(ILogger logger, Guid id, int attempt, string verdict);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaper: the lookup of {Id} found a provider message already settled on another row; treated as unknown.")]
    private static partial void LogClaimedElsewhere(ILogger logger, Guid id);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reaper: the lookup of {Id} failed with {ExceptionType}; treated as unknown.")]
    private static partial void LogLookupFailed(ILogger logger, Guid id, string exceptionType);
}
