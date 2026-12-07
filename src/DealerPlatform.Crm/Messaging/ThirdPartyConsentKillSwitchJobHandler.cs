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
/// New contexts on the platform login (dp_platform), bound to a tenant: the only login that may end an entitlement (Plan 4 Task 4 grants
/// dp_platform UPDATE of <c>EffectiveTo</c>; dp_app may only read). The Workers register it from <c>ConnectionStrings:Platform</c>; the
/// third-party consent kill switch is its only user there.
/// </summary>
public sealed class PlatformLoginContexts(Func<Guid, PlatformDbContext> open)
{
    /// <summary>A new context on the platform login with <paramref name="tenantId"/> in SESSION_CONTEXT. The caller disposes it.</summary>
    public PlatformDbContext Open(Guid tenantId) => open(tenantId);
}

/// <summary>
/// Job <see cref="CrmEvents.ThirdPartyConsentCheckJob"/> (Plan 4 Task 8, spec 7.9 safeguard 5): the daily kill switch of a tenant's
/// third-party lead consent override (<c>sms.allowThirdPartyLeadConsent</c>). refId is the tenant id.
/// <list type="number">
/// <item><b>Nothing to watch</b>: the tenant has no current or future <c>true</c> period of the entitlement (at any level) → no-op, and the job
/// is cancelled (no next run). The ops grant schedules it again.</item>
/// <item><b>Measure</b> (only while a period is in effect now), over the trailing <see cref="ThirdPartyConsentOptions.Window"/> (30 days) of
/// outbound messages that relied on third-party consent (<c>Message.ConsentCapturedBy = ThirdPartyLead</c>, ruling R12):
/// <list type="bullet">
/// <item><b>sends</b>: those Sent or Delivered, plus those Failed with a complaint code (a carrier-filtered message was still sent);</item>
/// <item><b>opt-outs</b>: distinct recipients of those sends with an SMS opt-out after the send, inside the window, from a STOP keyword or
/// phrase or a provider opt-out (<see cref="ThirdPartyConsent.OptOutSources"/>);</item>
/// <item><b>complaints</b>: those Failed with a provider code in <see cref="ThirdPartyConsentOptions.ComplaintCodes"/>.</item>
/// </list>
/// Zero sends → nothing happens. Otherwise, opt-outs ÷ sends above <see cref="ThirdPartyConsentOptions.MaxOptOutRate"/> or complaints ÷
/// sends above <see cref="ThirdPartyConsentOptions.MaxComplaintRate"/> trips the switch; below both, the next run is scheduled a day on.</item>
/// <item><b>Trip</b>, in one transaction on the platform login (<see cref="PlatformLoginContexts"/>): every current or future <c>true</c>
/// period of the key is ended through <see cref="EntitlementService.EndAsync(PlatformDbContext, Guid, DateTime, string, EditableBy, EntitlementPrecondition?, CancellationToken)"/>
/// with tier <see cref="EditableBy.System"/> and reason <see cref="KillSwitchReason"/>: the current one at now, each future one at its own
/// start (an empty period), so a booked later period cannot silently re-enable the override. Each end is a checked write on the row version
/// just read; a concurrent edit (<see cref="EntitlementWriteResult.PreconditionFailed"/>) rolls the attempt back and the rows are reloaded,
/// up to <see cref="ThirdPartyConsentOptions.MaxEndAttempts"/> times, then the run fails (the scheduler retries it). In the same transaction:
/// the operators' alert (a <c>platform.AuditLog</c> row with action <see cref="AlertAuditAction"/>, counts and rates only), the event
/// <see cref="CrmEvents.ThirdPartyConsentDisabled"/>, and the pause of the automated enrollments that rest only on third-party consent (see
/// <see cref="PauseAsync"/>). No next run.</item>
/// </list>
/// Logs ids, counts and rates only. Scoped.
/// </summary>
public sealed partial class ThirdPartyConsentKillSwitchJobHandler(
    EntitlementService entitlements, PlatformLoginContexts platform, EnrollmentService enrollments, ThirdPartyConsentOptions options,
    TimeProvider time, ILogger<ThirdPartyConsentKillSwitchJobHandler> logger) : IScheduledJobHandler
{
    /// <summary>The audit reason of the entitlement ends (carried from the Task 4 review).</summary>
    public const string KillSwitchReason = "auto-kill-switch";

    /// <summary>The operators' alert: <c>platform.AuditLog.Action</c>.</summary>
    public const string AlertAuditAction = "ThirdPartyConsent:KillSwitch";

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

        var periods = await Watched(db.Set<TenantEntitlement>().AsNoTracking(), now).Select(e => e.EffectiveFrom).ToListAsync(ct);
        if (periods.Count == 0)
        {
            await jobs.CancelAsync(Kind, job.RefId, ct);
            LogNothingToWatch(logger, tenantId);
            return;
        }

        if (periods.Any(from => from <= now))
        {
            var m = await MeasureAsync(db, now, ct);
            var optOutRate = m.Sends == 0 ? 0 : (double)m.OptOuts / m.Sends;
            var complaintRate = m.Sends == 0 ? 0 : (double)m.Complaints / m.Sends;
            LogMeasured(logger, tenantId, m.Sends, m.OptOuts, m.Complaints);
            if (m.Sends > 0 && (optOutRate > options.MaxOptOutRate || complaintRate > options.MaxComplaintRate))
            {
                await TripAsync(tenantId, now, m, optOutRate, complaintRate, ct);
                await jobs.CancelAsync(Kind, job.RefId, ct);
                return;
            }
        }

        await jobs.ScheduleAsync(Kind, job.RefId, now + Interval, ct);
    }

    /// <summary>The <c>true</c> periods of the key that are current or still to come (an empty period, ended at its start, is neither).</summary>
    private static IQueryable<TenantEntitlement> Watched(IQueryable<TenantEntitlement> rows, DateTime now) =>
        rows.Where(e => e.Key == EntitlementKeys.SmsAllowThirdPartyLeadConsent && e.Value == "true"
                        && (e.EffectiveTo == null || (e.EffectiveTo > now && e.EffectiveTo > e.EffectiveFrom)));

    private sealed record Measures(int Sends, int OptOuts, int Complaints);

    private async Task<Measures> MeasureAsync(PlatformDbContext db, DateTime now, CancellationToken ct)
    {
        var from = now - options.Window;
        var codes = options.ComplaintCodes.ToList();
        var sources = ThirdPartyConsent.OptOutSources.ToList();
        var sends = db.Set<Message>().AsNoTracking()
            .Where(m => m.Direction == Direction.Outbound && m.ConsentCapturedBy == ConsentCapturedBy.ThirdPartyLead && m.SentAt >= from && m.SentAt <= now
                        && (m.DeliveryStatus == DeliveryStatus.Sent || m.DeliveryStatus == DeliveryStatus.Delivered
                            || (m.DeliveryStatus == DeliveryStatus.Failed && m.ProviderFailureCode != null && codes.Contains(m.ProviderFailureCode))));
        var sent = await sends.CountAsync(ct);
        if (sent == 0)
            return new Measures(0, 0, 0);
        var complaints = await sends.CountAsync(m => m.DeliveryStatus == DeliveryStatus.Failed, ct);
        var optOuts = await db.Set<ContactConsent>().AsNoTracking()
            .Where(c => c.Channel == ContactChannel.Sms && c.Status == ConsentStatus.OptOut && sources.Contains(c.Source)
                        && c.CapturedAt >= from && c.CapturedAt <= now
                        && sends.Any(m => m.ToAddress == c.ContactPoint && m.SentAt < c.CapturedAt))
            .Select(c => c.ContactPoint).Distinct().CountAsync(ct);
        return new Measures(sent, optOuts, complaints);
    }

    private async Task TripAsync(Guid tenantId, DateTime now, Measures m, double optOutRate, double complaintRate, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= options.MaxEndAttempts; attempt++)
        {
            await using var ops = platform.Open(tenantId);
            await using var tx = await ops.Database.BeginTransactionAsync(ct);
            var targets = await Watched(ops.Set<TenantEntitlement>().AsNoTracking(), now)
                .OrderBy(e => e.EffectiveFrom).ThenBy(e => e.Id).Select(e => new { e.Id, e.EffectiveFrom, e.RowVersion }).ToListAsync(ct);
            if (BeforeEnd is { } hook)
                await hook(attempt);

            var conflict = false;
            foreach (var target in targets)
            {
                var endAt = target.EffectiveFrom <= now ? now : target.EffectiveFrom;
                var result = await entitlements.EndAsync(ops, target.Id, endAt, KillSwitchReason, EditableBy.System, new EntitlementPrecondition(target.RowVersion), ct);
                switch (result)
                {
                    case EntitlementWriteResult.Ok:
                        continue;
                    // A concurrent edit: shortened, ended or (not possible: no DELETE grant) removed since the read. Reload and retry.
                    case EntitlementWriteResult.PreconditionFailed or EntitlementWriteResult.NotFound or EntitlementWriteResult.Invalid:
                        conflict = true;
                        break;
                    default:
                        throw new InvalidOperationException($"Ending entitlement {target.Id} failed: {result.GetType().Name}.");
                }

                break;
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
            return;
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} has no current or future third-party consent override; the kill switch stops.")]
    private static partial void LogNothingToWatch(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId} third-party consent sends in the window: {Sends}, opt-outs {OptOuts}, complaints {Complaints}.")]
    private static partial void LogMeasured(ILogger logger, Guid tenantId, int sends, int optOuts, int complaints);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: ending the third-party consent override met a concurrent edit (attempt {Attempt}); reloading.")]
    private static partial void LogRetry(ILogger logger, Guid tenantId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Tenant {TenantId}: third-party consent kill switch tripped; {Periods} period(s) ended ({Sends} sends, opt-out rate {OptOutRate}, complaint rate {ComplaintRate}); {Paused} enrollment(s) paused.")]
    private static partial void LogTripped(ILogger logger, Guid tenantId, int periods, int sends, string optOutRate, string complaintRate, int paused);
}
