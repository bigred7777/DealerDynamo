using System.Globalization;
using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// New contexts on the kill switch's own login (role <c>dp_killswitch</c>, fix round 1 I1), bound to a tenant. The role is dp_app plus one grant:
/// UPDATE of <c>platform.TenantEntitlement</c> (<c>EffectiveTo</c>, <c>UpdatedAt</c>, <c>UpdatedBy</c>), so it can end an entitlement and
/// nothing else dp_app cannot do (migration <c>CrmConsentCapturedBy</c>). The Workers register it from <c>ConnectionStrings:KillSwitch</c>.
/// </summary>
public sealed class KillSwitchContexts(Func<Guid, PlatformDbContext> open)
{
    /// <summary>A new context on the kill switch login with <paramref name="tenantId"/> in SESSION_CONTEXT. The caller disposes it.</summary>
    public PlatformDbContext Open(Guid tenantId) => open(tenantId);
}

/// <summary>
/// Job <see cref="CrmEvents.ThirdPartyConsentCheckJob"/> (Plan 4 Task 8, spec 7.9 safeguard 5): the daily kill switch of a tenant's
/// third-party lead consent override (<c>sms.allowThirdPartyLeadConsent</c>). refId is the tenant id.
/// <list type="number">
/// <item><b>Nothing to watch</b>: the tenant has no current or future <c>true</c> period of the entitlement (at any level) → no-op, and the job
/// is cancelled (no next run). The ops grant schedules it again.</item>
/// <item><b>Measure</b> (only while a period is in effect now), over the trailing <see cref="ThirdPartyConsentOptions.Window"/> (30 days),
/// clamped to start no earlier than the current run of contiguous periods, never reaching back past a period this switch ended (fix rounds
/// 1 and 2, M6/N2: after a re-grant, even one starting exactly at the trip, the sends that tripped the old period are not counted again),
/// of outbound messages that relied on third-party consent (<c>Message.ConsentCapturedBy = ThirdPartyLead</c>, ruling R12):
/// <list type="bullet">
/// <item><b>sends</b>: those Sent or Delivered, plus those Failed with a complaint code (a carrier-filtered message was still sent);</item>
/// <item><b>opt-outs</b>: distinct recipients of those sends with an SMS opt-out after the send, inside the window, from a STOP keyword or
/// phrase or a provider opt-out (<see cref="ThirdPartyConsent.OptOutSources"/>);</item>
/// <item><b>complaints</b>: those Failed with a provider code in <see cref="ThirdPartyConsentOptions.ComplaintCodes"/>.</item>
/// </list>
/// Zero sends → nothing happens. Otherwise, opt-outs ÷ sends above <see cref="ThirdPartyConsentOptions.MaxOptOutRate"/> or complaints ÷
/// sends above <see cref="ThirdPartyConsentOptions.MaxComplaintRate"/> trips the switch; below both, the next run is scheduled a day on.</item>
/// <item><b>Trip</b>, in one transaction on the kill switch login (<see cref="KillSwitchContexts"/>): every current or future <c>true</c>
/// period of the key is ended through <see cref="EntitlementService.EndAsync(PlatformDbContext, Guid, DateTime, string, EditableBy, EntitlementPrecondition?, CancellationToken)"/>
/// with tier <see cref="EditableBy.System"/> and reason <see cref="KillSwitchReason"/>: the current one at now, each future one at its own
/// start (an empty period), so a booked later period cannot silently re-enable the override. Each end is a checked write on the row version
/// just read; a concurrent edit (<see cref="EntitlementWriteResult.PreconditionFailed"/>, or the row gone) rolls the attempt back and the rows
/// are reloaded, up to <see cref="ThirdPartyConsentOptions.MaxEndAttempts"/> times, then the run fails (the scheduler retries it). Any other
/// refusal (<see cref="EntitlementWriteResult.Invalid"/>: a bug, not a race) is logged at Error, rolled back, and the check is simply booked for
/// the next day (fix round 1, M7). In the same transaction:
/// the operators' alert (a <c>platform.AuditLog</c> row with action <see cref="AlertAuditAction"/>, counts and rates only), the event
/// <see cref="CrmEvents.ThirdPartyConsentDisabled"/>, and the pause of the automated enrollments that rest only on third-party consent (see
/// <see cref="PauseAsync"/>). No next run.</item>
/// </list>
/// Logs ids, counts and rates only. Scoped.
/// </summary>
public sealed partial class ThirdPartyConsentKillSwitchJobHandler(
    EntitlementService entitlements, KillSwitchContexts contexts, EnrollmentService enrollments, ThirdPartyConsentOptions options,
    TimeProvider time, ILogger<ThirdPartyConsentKillSwitchJobHandler> logger) : IScheduledJobHandler
{
    /// <summary>The audit reason of the entitlement ends (carried from the Task 4 review).</summary>
    public const string KillSwitchReason = "auto-kill-switch";

    /// <summary>The operators' alert: <c>platform.AuditLog.Action</c>.</summary>
    public const string AlertAuditAction = "ThirdPartyConsent:KillSwitch";

    /// <summary>
    /// Final fix wave (F9): the operators' alert when the kill switch login cannot end an entitlement (it cannot connect, or lacks the UPDATE of
    /// <c>platform.TenantEntitlement.EffectiveTo</c>): a <c>platform.AuditLog</c> row written through the job's own dp_app context. (The work
    /// list's <c>ThirdPartyConsent:KillSwitchUnavailable</c> exceeds the 32-character audit action column.)
    /// </summary>
    public const string UnavailableAuditAction = "ThirdPartyConsent:KillSwitchDown";

    /// <summary>F9: when a run that met a failing trip books the next one (on its own connection, so it survives the run's rollback).</summary>
    public static readonly TimeSpan RetryAfterFailedTrip = TimeSpan.FromHours(1);

    /// <summary>The stop reason (and timeline note) of an enrollment paused by the kill switch.</summary>
    public const string PauseReason = "third-party-consent-disabled";

    /// <summary>How often the check runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string Kind => CrmEvents.ThirdPartyConsentCheckJob;

    /// <summary>Test seam: awaited after each attempt has read the periods to end and before it ends them, with the attempt number (1-based).</summary>
    internal Func<int, Task>? BeforeEnd { get; set; }

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The kill switch needs a tenant context.");
        var now = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);
        var jobs = new SqlJobScheduler(db);

        // Every non-empty true period, past ones included (for the contiguous run behind the current one).
        var periods = await db.Set<TenantEntitlement>().AsNoTracking()
            .Where(e => e.Key == EntitlementKeys.SmsAllowThirdPartyLeadConsent && e.Value == "true" && (e.EffectiveTo == null || e.EffectiveTo > e.EffectiveFrom))
            .Select(e => new Period(e.Id, e.EffectiveFrom, e.EffectiveTo)).ToListAsync(ct);
        if (!periods.Any(p => p.To == null || p.To > now))
        {
            await jobs.CancelAsync(Kind, job.RefId, ct);
            LogNothingToWatch(logger, tenantId);
            return;
        }

        // Final fix wave (F9): the kill switch login is checked on every run, not only when it trips: one that cannot end an entitlement raises
        // the operators' alert (ids only) and the next run is booked; the job never fails for it, so it never gives up.
        if (!await CanEndEntitlementsAsync(contexts, tenantId, ct))
        {
            LogKillSwitchUnavailable(logger, tenantId);
            var anchor = periods.Where(p => p.From <= now && (p.To == null || p.To > now)).Select(p => p.Id).FirstOrDefault();
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.System), KillSwitchReason)))
                await db.AuditActionAsync(nameof(TenantEntitlement), anchor, UnavailableAuditAction,
                    JsonSerializer.Serialize(new { reason = "kill-switch-login-cannot-end-entitlements" }, Json), ct);
            await jobs.ScheduleAsync(Kind, job.RefId, now + Interval, ct);
            return;
        }

        // Fix round 2 (N2): periods this switch ended. Their end reason is on their audit rows (EndAsync changes EffectiveTo only).
        var ids = periods.Select(p => p.Id).ToList();
        var killed = (await db.Set<AuditLog>().AsNoTracking()
                .Where(a => a.EntityType == nameof(TenantEntitlement) && a.Action == AuditSettings.Update && a.Reason == KillSwitchReason
                            && a.ActorTier == nameof(EditableBy.System) && ids.Contains(a.EntityId))
                .Select(a => a.EntityId).Distinct().ToListAsync(ct)).ToHashSet();
        if (CoverageStart(periods, killed, now) is { } coveredSince)
        {
            var from = now - options.Window > coveredSince ? now - options.Window : coveredSince;
            var m = await MeasureAsync(db, from, now, ct);
            var optOutRate = m.Sends == 0 ? 0 : (double)m.OptOuts / m.Sends;
            var complaintRate = m.Sends == 0 ? 0 : (double)m.Complaints / m.Sends;
            LogMeasured(logger, tenantId, m.Sends, m.OptOuts, m.Complaints);
            if (m.Sends > 0 && (optOutRate > options.MaxOptOutRate || complaintRate > options.MaxComplaintRate))
            {
                bool tripped;
                try
                {
                    tripped = await TripAsync(tenantId, now, m, optOutRate, complaintRate, ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    // F9: a failing trip books the next run on a connection of its own first (this run's transaction rolls back with the
                    // rethrow), so the job is never given up after its attempts.
                    await using (var booking = db.CreateSibling())
                        await new SqlJobScheduler(booking).ScheduleAsync(Kind, job.RefId, now + RetryAfterFailedTrip, CancellationToken.None);
                    throw;
                }
                if (tripped)
                {
                    await jobs.CancelAsync(Kind, job.RefId, ct);
                    return;
                }
            }
        }

        await jobs.ScheduleAsync(Kind, job.RefId, now + Interval, ct);
    }

    /// <summary>The <c>true</c> periods of the key that are current or still to come (an empty period, ended at its start, is neither).</summary>
    private static IQueryable<TenantEntitlement> Watched(IQueryable<TenantEntitlement> rows, DateTime now) =>
        rows.Where(e => e.Key == EntitlementKeys.SmsAllowThirdPartyLeadConsent && e.Value == "true"
                        && (e.EffectiveTo == null || (e.EffectiveTo > now && e.EffectiveTo > e.EffectiveFrom)));

    private sealed record Period(Guid Id, DateTime From, DateTime? To);

    /// <summary>
    /// When the override has been in effect without a break up to <paramref name="now"/>: the earliest start among the periods in effect now,
    /// walked back through periods that end exactly where the run starts (a renewal booked back to back). The walk stops at a period this
    /// switch ended (<paramref name="killed"/>, fix round 2 N2): a re-grant starting exactly at a trip's end does not inherit the sends that
    /// tripped it. Null when none is in effect now.
    /// </summary>
    private static DateTime? CoverageStart(IReadOnlyList<Period> periods, IReadOnlySet<Guid> killed, DateTime now)
    {
        var current = periods.Where(p => p.From <= now && (p.To == null || p.To > now)).ToList();
        if (current.Count == 0)
            return null;
        var start = current.Min(p => p.From);
        while (periods.Where(p => p.To == start && p.From < start && !killed.Contains(p.Id)).Select(p => (DateTime?)p.From).Min() is { } earlier)
            start = earlier;
        return start;
    }

    /// <summary>
    /// Final fix wave (F9): whether the kill switch login can end an entitlement: a context on it opens and
    /// <c>HAS_PERMS_BY_NAME('platform.TenantEntitlement', 'OBJECT', 'UPDATE', 'EffectiveTo', 'COLUMN')</c> is 1. Any failure (a missing
    /// connection string, a login refused, a lost grant) is false; only the caller's cancellation is thrown.
    /// </summary>
    public static async Task<bool> CanEndEntitlementsAsync(KillSwitchContexts contexts, Guid tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contexts);
        try
        {
            await using var killSwitch = contexts.Open(tenantId);
            return (await killSwitch.Database.SqlQueryRaw<int>(
                    "SELECT ISNULL(HAS_PERMS_BY_NAME(N'platform.TenantEntitlement', N'OBJECT', N'UPDATE', N'EffectiveTo', N'COLUMN'), 0) AS Value")
                .ToListAsync(ct)).Single() == 1;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private sealed record Measures(int Sends, int OptOuts, int Complaints);

    private async Task<Measures> MeasureAsync(PlatformDbContext db, DateTime from, DateTime now, CancellationToken ct)
    {
        var codes = options.ComplaintCodes.ToList();
        var sources = ThirdPartyConsent.OptOutSources.ToList();
        // Final fix wave (F10): the send time is the claim's (SendingStartedAt), falling back to SentAt: a send the provider refused at once
        // (21610) is Failed with SentAt still its queue time, which may lie outside the window.
        var sends = db.Set<Message>().AsNoTracking()
            .Where(m => m.Direction == Direction.Outbound && m.ConsentCapturedBy == ConsentCapturedBy.ThirdPartyLead
                        && (m.SendingStartedAt ?? m.SentAt) >= from && (m.SendingStartedAt ?? m.SentAt) <= now
                        && (m.DeliveryStatus == DeliveryStatus.Sent || m.DeliveryStatus == DeliveryStatus.Delivered
                            || (m.DeliveryStatus == DeliveryStatus.Failed && m.ProviderFailureCode != null && codes.Contains(m.ProviderFailureCode))));
        var sent = await sends.CountAsync(ct);
        if (sent == 0)
            return new Measures(0, 0, 0);
        var complaints = await sends.CountAsync(m => m.DeliveryStatus == DeliveryStatus.Failed, ct);
        var optOuts = await db.Set<ContactConsent>().AsNoTracking()
            .Where(c => c.Channel == ContactChannel.Sms && c.Status == ConsentStatus.OptOut && sources.Contains(c.Source)
                        && c.CapturedAt >= from && c.CapturedAt <= now
                        && sends.Any(m => m.ToAddress == c.ContactPoint && (m.SendingStartedAt ?? m.SentAt) < c.CapturedAt))
            .Select(c => c.ContactPoint).Distinct().CountAsync(ct);
        return new Measures(sent, optOuts, complaints);
    }

    /// <summary>Ends the override (see the type remarks). False when an end was refused as Invalid (logged at Error, nothing written).</summary>
    private async Task<bool> TripAsync(Guid tenantId, DateTime now, Measures m, double optOutRate, double complaintRate, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= options.MaxEndAttempts; attempt++)
        {
            await using var ops = contexts.Open(tenantId);
            await using var tx = await ops.Database.BeginTransactionAsync(ct);
            var targets = await Watched(ops.Set<TenantEntitlement>().AsNoTracking(), now)
                .OrderBy(e => e.EffectiveFrom).ThenBy(e => e.Id).Select(e => new { e.Id, e.EffectiveFrom, e.RowVersion }).ToListAsync(ct);
            if (BeforeEnd is { } hook)
                await hook(attempt);
            // Final fix wave (T10): nothing left to end (ended meanwhile): no alert, no event, no pauses; nothing is left to watch either.
            if (targets.Count == 0)
            {
                await tx.RollbackAsync(ct);
                LogNothingToEnd(logger, tenantId);
                return true;
            }

            var conflict = false;
            foreach (var target in targets)
            {
                var endAt = target.EffectiveFrom <= now ? now : target.EffectiveFrom;
                var result = await entitlements.EndAsync(ops, target.Id, endAt, KillSwitchReason, EditableBy.System, new EntitlementPrecondition(target.RowVersion), ct);
                if (result is EntitlementWriteResult.Ok)
                    continue;
                // A concurrent edit: changed or (not possible: no DELETE grant) removed since the read. Reload and retry.
                if (result is EntitlementWriteResult.PreconditionFailed or EntitlementWriteResult.NotFound)
                {
                    conflict = true;
                    break;
                }

                // Anything else is not a race: retrying would only repeat it. Nothing is written; the next daily run looks again.
                await tx.RollbackAsync(ct);
                LogEndRefused(logger, tenantId, target.Id, result is EntitlementWriteResult.Invalid invalid ? invalid.Field : result.GetType().Name);
                return false;
            }

            if (conflict)
            {
                await tx.RollbackAsync(ct);
                LogRetry(logger, tenantId, attempt);
                continue;
            }

            var alerted = targets.FirstOrDefault(t => t.EffectiveFrom <= now)?.Id ?? targets.FirstOrDefault()?.Id ?? Guid.Empty;
            using (ops.BeginAuditActor(new AuditActor(nameof(EditableBy.System), KillSwitchReason)))
                await ops.AuditActionAsync(nameof(TenantEntitlement), alerted, AlertAuditAction, JsonSerializer.Serialize(new
                {
                    sends = m.Sends, optOuts = m.OptOuts, complaints = m.Complaints,
                    optOutRate = Math.Round(optOutRate, 6), complaintRate = Math.Round(complaintRate, 6),
                    maxOptOutRate = options.MaxOptOutRate, maxComplaintRate = options.MaxComplaintRate, windowDays = options.Window.TotalDays,
                    endedEntitlementIds = targets.Select(t => t.Id).ToList(),
                }, Json), ct);
            ops.Outbox.Enqueue(CrmEvents.ThirdPartyConsentDisabled, new ThirdPartyConsentDisabledEvent(alerted), null);
            var paused = await PauseAsync(ops, ct);
            await ops.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            LogTripped(logger, tenantId, targets.Count, m.Sends, optOutRate.ToString("0.####", CultureInfo.InvariantCulture),
                complaintRate.ToString("0.####", CultureInfo.InvariantCulture), paused);
            return true;
        }

        throw new InvalidOperationException(
            $"The third-party consent kill switch could not end the entitlement of tenant {tenantId} after {options.MaxEndAttempts} attempts (concurrent edits).");
    }

    /// <summary>
    /// Ruling R12: pauses (<see cref="EnrollmentService.StopAsync"/> with <c>autoOnly</c>, reason <see cref="PauseReason"/>, one timeline note
    /// each) the Active enrollments with an automated step pending in a process that has an automated SMS step, whose lead's customer's
    /// qualifying SMS consent is third-party only: at least one of the customer's numbers has a <c>ThirdPartyLead</c> opt-in as its latest row,
    /// and none has a written dealer opt-in with evidence. Staff tasks stay open. Returns how many enrollments were paused.
    /// </summary>
    private async Task<int> PauseAsync(PlatformDbContext db, CancellationToken ct)
    {
        var candidates = await (
                from e in db.Set<ProcessEnrollment>()
                join l in db.Set<Lead>() on e.LeadId equals l.Id
                where e.Status == EnrollmentStatus.Active && e.CurrentStepId != null
                      && db.Set<SalesProcessStep>().Any(s => s.SalesProcessId == e.SalesProcessId && s.AutoSend && s.StepType == TaskType.Sms)
                select new { LeadId = l.Id, l.CustomerId })
            .Distinct().ToListAsync(ct);
        if (candidates.Count == 0)
            return 0;

        var customerIds = candidates.Select(c => c.CustomerId).Distinct().ToList();
        var phones = await db.Set<CustomerPhone>().AsNoTracking().Where(p => customerIds.Contains(p.CustomerId))
            .Select(p => new { p.CustomerId, p.Number }).ToListAsync(ct);
        var numbers = phones.Select(p => p.Number).Distinct().ToList();
        var latest = (await ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().AsNoTracking()
                    .Where(c => c.Channel == ContactChannel.Sms && numbers.Contains(c.ContactPoint)))
                .Select(c => new { c.ContactPoint, c.Status, c.CapturedBy, c.Basis, c.EvidenceRef }).ToListAsync(ct))
            .GroupBy(c => c.ContactPoint).ToDictionary(g => g.Key, g => g.First());

        var thirdPartyOnly = new HashSet<Guid>();
        foreach (var customer in phones.GroupBy(p => p.CustomerId))
        {
            var rows = customer.Select(p => latest.GetValueOrDefault(p.Number)).Where(r => r is { Status: ConsentStatus.OptIn }).ToList();
            var dealer = rows.Any(r => r!.CapturedBy == ConsentCapturedBy.Dealer && r.Basis == ConsentBasis.Written && !string.IsNullOrWhiteSpace(r.EvidenceRef));
            if (!dealer && rows.Any(r => r!.CapturedBy == ConsentCapturedBy.ThirdPartyLead))
                thirdPartyOnly.Add(customer.Key);
        }

        var paused = 0;
        foreach (var lead in candidates.Where(c => thirdPartyOnly.Contains(c.CustomerId)).Select(c => c.LeadId).Distinct())
            paused += await enrollments.StopAsync(db, lead, PauseReason, autoOnly: true, ct);
        return paused;
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Tenant {TenantId}: the third-party consent kill switch login cannot end entitlements (connection or grant); operators alerted, the check runs again tomorrow.")]
    private static partial void LogKillSwitchUnavailable(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: the third-party consent override was already ended when the kill switch tripped; nothing to do.")]
    private static partial void LogNothingToEnd(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} has no current or future third-party consent override; the kill switch stops.")]
    private static partial void LogNothingToWatch(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} third-party consent sends in the window: {Sends}, opt-outs {OptOuts}, complaints {Complaints}.")]
    private static partial void LogMeasured(ILogger logger, Guid tenantId, int sends, int optOuts, int complaints);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Tenant {TenantId}: the third-party consent kill switch could not end entitlement {EntitlementId} ({Refusal}); nothing was changed, the check runs again tomorrow.")]
    private static partial void LogEndRefused(ILogger logger, Guid tenantId, Guid entitlementId, string refusal);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: ending the third-party consent override met a concurrent edit (attempt {Attempt}); reloading.")]
    private static partial void LogRetry(ILogger logger, Guid tenantId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Tenant {TenantId}: third-party consent kill switch tripped; {Periods} period(s) ended ({Sends} sends, opt-out rate {OptOutRate}, complaint rate {ComplaintRate}); {Paused} enrollment(s) paused.")]
    private static partial void LogTripped(ILogger logger, Guid tenantId, int periods, int sends, string optOutRate, string complaintRate, int paused);
}
