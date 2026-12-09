using DealerPlatform.Caching;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Messaging;

public enum RevocationOutcome { Ok, NotFound, Stale, Invalid, NotOpen }

/// <summary>What the two-business-day job did.</summary>
public enum AutoConvertOutcome { Nothing, Converted, Escalated }

/// <param name="RowVersion">The record's new row version (confirm/dismiss).</param>
/// <param name="ConsentId">The OptOut row written (confirm, staff opt-out).</param>
public sealed record RevocationResult(
    RevocationOutcome Outcome, byte[]? RowVersion = null, Guid? ConsentId = null, IReadOnlyDictionary<string, string>? Errors = null)
{
    public static RevocationResult Invalid(string field, string error) =>
        new(RevocationOutcome.Invalid, Errors: new Dictionary<string, string>(StringComparer.Ordinal) { [field] = error });
}

/// <summary>
/// Possible revocations (Tier 3; user decision U4, ruling R35) and the opt-outs that resolve them. Stateless (singleton): every call works
/// on the caller's <see cref="PlatformDbContext"/>, in the caller's transaction when there is one. Writes only <c>crm.*</c>, the outbox and
/// scheduled jobs. Logs ids and statuses only.
/// <list type="bullet">
/// <item><b>Flag</b> (<see cref="FlagAsync"/>): records an Open <see cref="PossibleRevocation"/> unless one is open for the point,
/// schedules <see cref="CrmEvents.RevocationAutoConvertJob"/> at <see cref="AutoConvertBusinessDays"/> business days in the rooftop's zone
/// (<see cref="BusinessDays"/>) and enqueues <c>crm.revocation.flagged</c>.</item>
/// <item><b>Close</b> (<see cref="CloseOpenAsync"/>): any OptOut written for the point closes its Open flag as Confirmed, an inbound
/// re-opt-in closes it as Dismissed (the customer asked to be texted), and the auto-convert job is cancelled. So a flag can never turn
/// into an opt-out after a later explicit START.</item>
/// <item><b>Staff</b> (<see cref="ConfirmAsync"/>, <see cref="DismissAsync"/>, <see cref="StaffOptOutAsync"/>): see each.</item>
/// <item><b>Auto-convert or escalate</b> (<see cref="AutoConvertAsync"/>): the job's work, idempotent. Only phrase flags become an opt-out;
/// word, wrong-number and who-is-this flags are escalated to managers and stay Open (fix round 1, U6).</item>
/// </list>
/// Every opt-out here is written through <see cref="CustomerService.RecordPointConsent"/> with the basis chosen by this code path, as
/// <c>ConsentCapturedBy.Dealer</c> (Plan 4 Task 8: who captured it is not meaningful for an opt-out).
/// </summary>
public sealed partial class RevocationService(
    CustomerService customers, ITenantSettingsCache settings, IEnrollmentStopper stopper, TimeProvider time, ILogger<RevocationService> logger)
{
    public const int AutoConvertBusinessDays = 2;
    public const string AutoConvertSource = "system:auto-convert";
    public const string StaffRequestEvidence = "staff-request";

    /// <summary>The DismissReason written when an inbound re-opt-in closes an Open flag.</summary>
    public const string OptedInReason = "customer-opted-in";

    public static string EvidenceFor(Guid revocationId) => $"revocation:{revocationId}";

    public static string StaffSource(Guid? userId) => $"staff:{userId?.ToString("N") ?? "operator"}";

    /// <summary>Whether an Open possible revocation exists for exactly (<paramref name="channel"/>, <paramref name="point"/>).</summary>
    public static Task<bool> HasOpenFlagAsync(PlatformDbContext db, ContactChannel channel, string point, CancellationToken ct) =>
        db.Set<PossibleRevocation>().AnyAsync(r => r.Channel == channel && r.ContactPoint == point && r.Status == PossibleRevocationStatus.Open, ct);

    /// <summary>
    /// The point's consent lock (<see cref="ContactPointLock"/>), so two concurrent STOPs see each other and only the first sends a
    /// confirmation. Needs an open transaction.
    /// </summary>
    public static Task LockPointAsync(PlatformDbContext db, ContactChannel channel, string point, CancellationToken ct) =>
        ContactPointLock.AcquireAsync(db, channel, point, ct);

    /// <summary>
    /// Records an Open possible revocation for the point (raised by <paramref name="messageId"/>, at <paramref name="rooftopId"/>), under the
    /// point's consent lock. Inserted with one statement guarded by the filtered unique index, so a concurrent flag is absorbed. The message
    /// row must already be saved. When one is already Open:
    /// <list type="bullet">
    /// <item><b>Upgrade (fix round 2, NI1)</b>: the open flag is not a Phrase flag and this detection is: its <c>Trigger</c> becomes Phrase,
    /// <c>EscalatedAt</c> is cleared, <c>MessageId</c> moves to this message (the latest, phrase-level evidence that staff review; the earlier
    /// message stays in the thread and the audit trail records the change; <c>DetectedAt</c> keeps the first detection), and the job is
    /// rescheduled at <see cref="AutoConvertBusinessDays"/> business days from now (same calculation and start rule, R37). Returns the id.
    /// No second <c>crm.revocation.flagged</c>.</item>
    /// <item>Otherwise nothing changes (a Phrase flag is never downgraded): null.</item>
    /// </list>
    /// <paramref name="notifyStaff"/> false (a reply received while the dealer is Suspended, Plan 5 Task 5): everything above happens
    /// (the flag, its auto-convert job due from <paramref name="now"/>), only <c>crm.revocation.flagged</c>, which the realtime layer turns
    /// into a staff notification, is not enqueued. The flag waits in the staff review list.
    /// </summary>
    public async Task<Guid?> FlagAsync(
        PlatformDbContext db, ContactChannel channel, string point, Guid? customerId, Guid messageId, Guid rooftopId, PossibleRevocationTrigger trigger,
        DateTime now, CancellationToken ct, bool notifyStaff = true)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A possible revocation needs a tenant context.");
        await LockPointAsync(db, channel, point, ct);
        var existing = await db.Set<PossibleRevocation>()
            .SingleOrDefaultAsync(r => r.Channel == channel && r.ContactPoint == point && r.Status == PossibleRevocationStatus.Open, ct);
        if (existing is not null)
        {
            if (existing.Trigger == PossibleRevocationTrigger.Phrase || trigger != PossibleRevocationTrigger.Phrase)
                return null;
            existing.Trigger = PossibleRevocationTrigger.Phrase;
            existing.EscalatedAt = null;
            existing.MessageId = messageId;
            var upgradeDue = await DueAsync(tenantId, rooftopId, now, ct);
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.RevocationAutoConvertJob, existing.Id, upgradeDue, ct);
            LogUpgraded(logger, existing.Id, upgradeDue);
            return existing.Id;
        }

        var id = Guid.NewGuid();
        var channelText = channel.ToString();
        var open = nameof(PossibleRevocationStatus.Open);
        var triggerText = trigger.ToString();
        var actor = db.Tenant.UserId;
        var inserted = await db.Database.ExecuteSqlAsync($"""
            BEGIN TRY
                INSERT crm.PossibleRevocation (Id, TenantId, ContactPoint, Channel, CustomerId, MessageId, DetectedAt, Status, [Trigger], CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
                VALUES ({id}, {tenantId}, {point}, {channelText}, {customerId}, {messageId}, {now}, {open}, {triggerText}, {now}, {now}, {actor}, {actor});
            END TRY
            BEGIN CATCH
                IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
            END CATCH
            """, ct);
        if (inserted <= 0)
            return null;

        var due = await DueAsync(tenantId, rooftopId, now, ct);
        await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.RevocationAutoConvertJob, id, due, ct);
        // Plan 5 Task 5: a Suspended dealer's flag is recorded and scheduled the same way, without the realtime staff notification.
        if (notifyStaff)
            db.Outbox.Enqueue(CrmEvents.RevocationFlagged, new RevocationFlaggedEvent(id, customerId, rooftopId), rooftopId);
        LogFlagged(logger, id, channel, trigger, due);
        return id;
    }

    private async Task<DateTime> DueAsync(Guid tenantId, Guid rooftopId, DateTime now, CancellationToken ct) =>
        BusinessDays.AddBusinessDays(now, AutoConvertBusinessDays, RooftopClock.Zone(await settings.GetAsync(tenantId, ct), tenantId, rooftopId));

    /// <summary>
    /// Closes the point's Open flag, if any, as <paramref name="status"/> (Confirmed after an opt-out, Dismissed after a re-opt-in) and
    /// cancels its auto-convert job. Tracked changes: the caller saves.
    /// </summary>
    public async Task CloseOpenAsync(
        PlatformDbContext db, ContactChannel channel, string point, PossibleRevocationStatus status, Guid? resolvedBy, string? reason, DateTime now,
        CancellationToken ct)
    {
        var open = await db.Set<PossibleRevocation>()
            .Where(r => r.Channel == channel && r.ContactPoint == point && r.Status == PossibleRevocationStatus.Open).ToListAsync(ct);
        foreach (var flag in open)
        {
            flag.Status = status;
            flag.ResolvedBy = resolvedBy;
            flag.ResolvedAt = now;
            if (status == PossibleRevocationStatus.Dismissed)
                flag.DismissReason = reason;
            await new SqlJobScheduler(db).CancelAsync(CrmEvents.RevocationAutoConvertJob, flag.Id, ct);
            LogClosed(logger, flag.Id, status);
        }
    }

    /// <summary>
    /// Staff confirm (<c>lead.assign</c>): writes an OptOut (<c>Verbal</c>, <c>Source staff:{userId}</c>, <c>EvidenceRef revocation:{id}</c>),
    /// sets Confirmed, cancels the job and stops automated cadence steps. One transaction; <paramref name="rowVersion"/> is the caller's
    /// If-Match (Stale on mismatch). Outside <paramref name="allowedRooftops"/> (the flagged conversation's rooftop) → NotFound.
    /// </summary>
    public Task<RevocationResult> ConfirmAsync(
        PlatformDbContext db, Guid id, byte[] rowVersion, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct) =>
        ResolveAsync(db, id, rowVersion, allowedRooftops, async (flag, now, token) =>
        {
            var consent = customers.RecordPointConsent(db, flag.CustomerId, flag.Channel, flag.ContactPoint, ConsentStatus.OptOut, ConsentBasis.Verbal,
                StaffSource(db.Tenant.UserId), EvidenceFor(flag.Id), ConsentCapturedBy.Dealer);
            flag.Status = PossibleRevocationStatus.Confirmed;
            if (flag.CustomerId is { } customerId)
                await stopper.StopForCustomerAsync(db, customerId, EnrollmentStopReasons.OptedOut, autoOnly: true, token);
            return consent.Id;
        }, ct);

    /// <summary>
    /// Staff dismiss (<c>lead.assign</c>): needs a reason (1-500 characters, kept in <c>DismissReason</c>; the record is audited), sets
    /// Dismissed and cancels the job. Same concurrency and scope rules as <see cref="ConfirmAsync"/>.
    /// </summary>
    public Task<RevocationResult> DismissAsync(
        PlatformDbContext db, Guid id, byte[] rowVersion, string? reason, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        var clean = reason?.Trim();
        if (string.IsNullOrEmpty(clean))
            return Task.FromResult(RevocationResult.Invalid("reason", "A reason is required to dismiss a possible revocation."));
        if (clean.Length > PossibleRevocationConfiguration.MaxDismissReasonLength)
            return Task.FromResult(RevocationResult.Invalid("reason", $"At most {PossibleRevocationConfiguration.MaxDismissReasonLength} characters."));
        return ResolveAsync(db, id, rowVersion, allowedRooftops, (flag, _, _) =>
        {
            flag.Status = PossibleRevocationStatus.Dismissed;
            flag.DismissReason = clean;
            return Task.FromResult<Guid?>(null);
        }, ct);
    }

    /// <summary>
    /// Confirm/dismiss in one transaction run by <see cref="LeadTransaction.RunAsync{T}"/> (M1, R36: a deadlock victim is redone, not a 500).
    /// Lock order, as for inbound opt-outs: the record is read, then the point's consent lock is taken, then the UPDATE carries the
    /// caller's row version (a concurrent change, or the job, since the caller's read is Stale).
    /// </summary>
    private async Task<RevocationResult> ResolveAsync(
        PlatformDbContext db, Guid id, byte[] rowVersion, IReadOnlySet<Guid> allowedRooftops,
        Func<PossibleRevocation, DateTime, CancellationToken, Task<Guid?>> apply, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rooftop = await RooftopOfAsync(db, id, ct);
        if (rooftop is not { } at || !allowedRooftops.Contains(at))
            return new RevocationResult(RevocationOutcome.NotFound);

        PossibleRevocation? resolved = null;
        RevocationResult result;
        try
        {
            result = await LeadTransaction.RunAsync(db, async token =>
            {
                var flag = await db.Set<PossibleRevocation>().SingleOrDefaultAsync(r => r.Id == id, token);
                if (flag is null)
                    return new RevocationResult(RevocationOutcome.NotFound);
                if (!flag.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return new RevocationResult(RevocationOutcome.Stale);
                if (flag.Status != PossibleRevocationStatus.Open)
                    return new RevocationResult(RevocationOutcome.NotOpen);

                db.Entry(flag).Property(r => r.RowVersion).OriginalValue = rowVersion;
                var now = time.GetUtcNow().UtcDateTime;
                await LockPointAsync(db, flag.Channel, flag.ContactPoint, token);
                var consentId = await apply(flag, now, token);
                flag.ResolvedBy = db.Tenant.UserId;
                flag.ResolvedAt = now;
                await new SqlJobScheduler(db).CancelAsync(CrmEvents.RevocationAutoConvertJob, flag.Id, token);
                resolved = flag;
                return new RevocationResult(RevocationOutcome.Ok, ConsentId: consentId);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // RunAsync rolled back and cleared the tracker.
            return new RevocationResult(RevocationOutcome.Stale);
        }

        if (result.Outcome != RevocationOutcome.Ok || resolved is null)
            return result;
        LogClosed(logger, resolved.Id, resolved.Status);
        // The row version after the commit (RunAsync saved the tracked entity).
        return result with { RowVersion = resolved.RowVersion };
    }

    /// <summary>The rooftop of the flagged message's conversation (where the record is scoped), or null when the record does not exist.</summary>
    public static Task<Guid?> RooftopOfAsync(PlatformDbContext db, Guid revocationId, CancellationToken ct) =>
        (from r in db.Set<PossibleRevocation>()
         join m in db.Set<Message>().IgnoreQueryFilters() on r.MessageId equals m.Id
         join c in db.Set<Conversation>().IgnoreQueryFilters() on m.ConversationId equals c.Id
         where r.Id == revocationId
         select c.RooftopId).FirstOrDefaultAsync(ct);

    /// <summary>
    /// "Customer asked to stop" (<c>POST /api/customers/{id}/opt-out</c>, <c>lead.write</c>): an OptOut for one of the customer's own
    /// points (<c>Verbal</c>, <c>Source staff:{userId}</c>, <c>EvidenceRef</c> <paramref name="evidenceRef"/> or <c>staff-request</c>); the point's Open flag becomes Confirmed (resolved
    /// by the user) and automated cadence steps stop. One transaction. NotFound for an unknown customer; Invalid for another channel than
    /// Sms/Email or a point that is not the customer's.
    /// </summary>
    public async Task<RevocationResult> StaffOptOutAsync(
        PlatformDbContext db, Guid customerId, ContactChannel? channel, string? contactPoint, CancellationToken ct, string? evidenceRef = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (channel is not (ContactChannel.Sms or ContactChannel.Email))
            return RevocationResult.Invalid("channel", "Must be Sms or Email.");
        var evidence = string.IsNullOrWhiteSpace(evidenceRef) ? StaffRequestEvidence : evidenceRef.Trim();
        if (evidence.Length > 400)
            return RevocationResult.Invalid("evidenceRef", "At most 400 characters.");
        var point = channel == ContactChannel.Sms ? ContactPoints.NormalizePhone(contactPoint ?? "") : ContactPoints.NormalizeEmail(contactPoint ?? "");
        if (point is null)
            return RevocationResult.Invalid("contactPoint", channel == ContactChannel.Sms ? "Not a valid phone number." : "Not a valid email address.");
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == customerId, ct))
            return new RevocationResult(RevocationOutcome.NotFound);
        var owned = channel == ContactChannel.Sms
            ? await db.Set<CustomerPhone>().AnyAsync(p => p.CustomerId == customerId && p.Number == point, ct)
            : await db.Set<CustomerEmail>().AnyAsync(e => e.CustomerId == customerId && e.Address == point, ct);
        if (!owned)
            return RevocationResult.Invalid("contactPoint", channel == ContactChannel.Sms
                ? "Not one of the customer's phone numbers." : "Not one of the customer's email addresses.");

        var consentId = await LeadTransaction.RunAsync(db, token =>
        {
            var userId = db.Tenant.UserId;
            return RecordOptOutAsync(db, customerId, channel.Value, point, ConsentBasis.Verbal, StaffSource(userId), evidence, userId, token);
        }, ct);
        LogStaffOptOut(logger, customerId, channel.Value);
        return new RevocationResult(RevocationOutcome.Ok, ConsentId: consentId);
    }

    /// <summary>
    /// A provider refused a send because the recipient opted out at the carrier or provider (Plan 4 Task 1, spec 7.1: Twilio 21610). The
    /// same steps as <see cref="StaffOptOutAsync"/>, in the caller's open transaction (the caller saves and commits): the point's consent
    /// lock, an OptOut (<c>InboundInitiated</c>: the recipient's own STOP, seen by the provider; <c>Source</c>
    /// <paramref name="source"/>, <c>EvidenceRef</c> <paramref name="evidenceRef"/>), the point's Open flag Confirmed (no resolving user) and
    /// automated cadence steps stopped. <paramref name="point"/> is already normalized (the stored recipient of an outbound message).
    /// </summary>
    public async Task<Guid> ProviderOptOutAsync(
        PlatformDbContext db, Guid? customerId, ContactChannel channel, string point, string source, string evidenceRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A provider opt-out needs an open transaction (the point's consent lock).");
        var consentId = await RecordOptOutAsync(db, customerId, channel, point, ConsentBasis.InboundInitiated, source, evidenceRef, null, ct);
        LogProviderOptOut(logger, customerId, channel);
        return consentId;
    }

    /// <summary>The shared opt-out steps of staff and provider opt-outs: point lock, OptOut row, open flag Confirmed, automated steps stopped.</summary>
    private async Task<Guid> RecordOptOutAsync(
        PlatformDbContext db, Guid? customerId, ContactChannel channel, string point, ConsentBasis basis, string source, string? evidence,
        Guid? resolvedBy, CancellationToken ct)
    {
        await LockPointAsync(db, channel, point, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var consent = customers.RecordPointConsent(db, customerId, channel, point, ConsentStatus.OptOut, basis, source, evidence, ConsentCapturedBy.Dealer);
        await CloseOpenAsync(db, channel, point, PossibleRevocationStatus.Confirmed, resolvedBy, null, now, ct);
        if (customerId is { } id)
            await stopper.StopForCustomerAsync(db, id, EnrollmentStopReasons.OptedOut, autoOnly: true, ct);
        return consent.Id;
    }

    /// <summary>
    /// The <see cref="CrmEvents.RevocationAutoConvertJob"/> work, in the job host's transaction (the host saves and commits). Lock order
    /// (M1, R36), the same as staff confirm and inbound opt-outs: the record is read without a lock, the point's consent lock is taken, then
    /// the record is read again with UPDLOCK. Still Open, then:
    /// <list type="bullet">
    /// <item><see cref="PossibleRevocationTrigger.Phrase"/> → an OptOut (<c>Verbal</c>, <c>Source system:auto-convert</c>,
    /// <c>EvidenceRef revocation:{id}</c>), status AutoConverted, automated cadence steps stopped.</item>
    /// <item>Any other trigger (a single word, wrong number, who is this; U6) → never an opt-out by timeout: <c>EscalatedAt</c> is set and
    /// <c>crm.revocation.escalated</c> enqueued (once); the record stays Open, so automated and marketing sends stay paused until staff
    /// resolve it.</item>
    /// </list>
    /// Anything else (gone, confirmed, dismissed, converted, already escalated) → nothing. Idempotent.
    /// </summary>
    public async Task<AutoConvertOutcome> AutoConvertAsync(PlatformDbContext db, Guid revocationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var point = await db.Set<PossibleRevocation>().AsNoTracking().Where(r => r.Id == revocationId)
            .Select(r => new { r.Channel, r.ContactPoint }).SingleOrDefaultAsync(ct);
        if (point is null)
        {
            LogNotConverted(logger, revocationId);
            return AutoConvertOutcome.Nothing;
        }

        await LockPointAsync(db, point.Channel, point.ContactPoint, ct);
        var flag = await db.Set<PossibleRevocation>()
            .FromSql($"SELECT * FROM crm.PossibleRevocation WITH (UPDLOCK, ROWLOCK) WHERE Id = {revocationId}")
            .SingleOrDefaultAsync(ct);
        if (flag is not { Status: PossibleRevocationStatus.Open })
        {
            LogNotConverted(logger, revocationId);
            return AutoConvertOutcome.Nothing;
        }

        var now = time.GetUtcNow().UtcDateTime;
        if (flag.Trigger != PossibleRevocationTrigger.Phrase)
        {
            if (flag.EscalatedAt is not null)
            {
                LogNotConverted(logger, revocationId);
                return AutoConvertOutcome.Nothing;
            }

            flag.EscalatedAt = now;
            if (await RooftopOfAsync(db, flag.Id, ct) is { } rooftopId)
                db.Outbox.Enqueue(CrmEvents.RevocationEscalated, new RevocationEscalatedEvent(flag.Id, flag.CustomerId, rooftopId), rooftopId);
            LogEscalated(logger, flag.Id, flag.Trigger);
            return AutoConvertOutcome.Escalated;
        }

        customers.RecordPointConsent(db, flag.CustomerId, flag.Channel, flag.ContactPoint, ConsentStatus.OptOut, ConsentBasis.Verbal,
            AutoConvertSource, EvidenceFor(flag.Id), ConsentCapturedBy.Dealer);
        flag.Status = PossibleRevocationStatus.AutoConverted;
        flag.ResolvedAt = now;
        flag.ResolvedBy = null;
        if (flag.CustomerId is { } customerId)
            await stopper.StopForCustomerAsync(db, customerId, EnrollmentStopReasons.OptedOut, autoOnly: true, ct);
        LogClosed(logger, flag.Id, flag.Status);
        return AutoConvertOutcome.Converted;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Possible revocation {RevocationId} flagged on {Channel} ({Trigger}); due at {DueUtc:O} unless resolved.")]
    private static partial void LogFlagged(ILogger logger, Guid revocationId, ContactChannel channel, PossibleRevocationTrigger trigger, DateTime dueUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Possible revocation {RevocationId} upgraded to a phrase flag; due again at {DueUtc:O}.")]
    private static partial void LogUpgraded(ILogger logger, Guid revocationId, DateTime dueUtc);

    [LoggerMessage(Level = LogLevel.Information, Message = "Possible revocation {RevocationId} ({Trigger}) escalated to managers; it stays open.")]
    private static partial void LogEscalated(ILogger logger, Guid revocationId, PossibleRevocationTrigger trigger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Possible revocation {RevocationId} closed as {Status}.")]
    private static partial void LogClosed(ILogger logger, Guid revocationId, PossibleRevocationStatus status);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Possible revocation {RevocationId} is not open; nothing to convert.")]
    private static partial void LogNotConverted(ILogger logger, Guid revocationId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Staff recorded an opt-out for customer {CustomerId} on {Channel}.")]
    private static partial void LogStaffOptOut(ILogger logger, Guid customerId, ContactChannel channel);

    [LoggerMessage(Level = LogLevel.Information, Message = "A provider reported an opt-out for customer {CustomerId} on {Channel}.")]
    private static partial void LogProviderOptOut(ILogger logger, Guid? customerId, ContactChannel channel);
}
