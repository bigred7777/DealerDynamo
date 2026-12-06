using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Processes;

public enum EnrollOutcome
{
    /// <summary>A new enrollment was created (<see cref="EnrollResult.EnrollmentId"/>).</summary>
    Enrolled,
    /// <summary>The lead already has an Active enrollment (<see cref="EnrollResult.EnrollmentId"/> names it); nothing changed.</summary>
    AlreadyEnrolled,
    /// <summary>The named process does not exist or is inactive, or (none named) no active process matches the lead.</summary>
    NoProcess,
    LeadNotFound,
    /// <summary>The lead is not open (<c>New</c> or <c>Working</c>): a duplicate, converted, bad or lost lead is never enrolled.</summary>
    NotEnrollable,
}

public sealed record EnrollResult(EnrollOutcome Outcome, Guid? EnrollmentId = null);

/// <summary>
/// Sales-process enrollments (Plan 3 Task 13). Stateless (singleton): every call works on the caller's <see cref="PlatformDbContext"/>
/// INSIDE the caller's transaction (lead processing, the enroll/stop endpoints, the step job, the inbound stop hook, lead and
/// opportunity changes) and leaves <c>SaveChanges</c> to the caller; the job schedule/cancel calls run at once on that transaction.
/// Writes only <c>crm.*</c> and scheduled jobs. Logs ids and reason slugs only.
/// <list type="bullet">
/// <item><b>Enroll</b> (<see cref="EnrollAsync"/>): locks the lead row (UPDLOCK), so concurrent enrolls of one lead take turns; only an
/// open lead (<c>New</c>/<c>Working</c>) is enrolled; an existing Active enrollment is a no-op (backstop: the filtered unique index
/// <c>UX_ProcessEnrollment_Lead_Active</c>); a Paused one is stopped (<see cref="ReenrolledReason"/>, its open tasks cancelled) and
/// replaced. The process is the one named, else the oldest active process whose
/// <c>AppliesToSourceCategory</c> is the lead source's category, else the oldest active one with no category. Every manual step becomes a
/// <see cref="CrmTask"/> due at <c>EnrolledAt + OffsetMinutes</c>, assigned to the lead's salesperson, else its BDC user, else nobody
/// (unassigned; managers see it in the open-task lists). The first auto step becomes <c>CurrentStepId</c> and job
/// <see cref="CrmEvents.ProcessStepJob"/> (refId = enrollment id) is scheduled at its due time.</item>
/// <item><b>Stop</b> (<see cref="StopAsync"/>): see there.</item>
/// </list>
/// Offsets are counted from <c>EnrolledAt</c>; after a hold the step job keeps the spacing between steps instead (fix round 1, R40).
/// </summary>
public sealed partial class EnrollmentService(TimeProvider time, ILogger<EnrollmentService> logger)
{
    public const string OpportunityLostReason = "opportunity-lost";

    /// <summary>The stop reason of a Paused enrollment replaced by a new enrollment of the same lead.</summary>
    public const string ReenrolledReason = "re-enrolled";

    /// <summary><see cref="ProcessEnrollment.StopReason"/> holds at most this many characters.</summary>
    public const int MaxStopReasonLength = 200;

    /// <summary><see cref="Activity.Outcome"/> of the timeline note written when an enrollment (or its automated steps) stops.</summary>
    public const string StoppedOutcome = "process_stopped";

    private const int MaxTitleLength = 200;

    /// <summary>The stop reason for a lead reaching a terminal status, e.g. <c>lead-lost</c>.</summary>
    public static string LeadStopReason(LeadStatus status) => "lead-" + status.ToString().ToLowerInvariant();

    /// <summary>Whether a step is sent by the system (an auto Email or Sms step with a template) rather than given to staff as a task.</summary>
    public static bool IsAutomated(SalesProcessStep step)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.AutoSend && step.StepType is TaskType.Email or TaskType.Sms;
    }

    /// <summary>Enrolls <paramref name="leadId"/> as described on <see cref="EnrollmentService"/>. The lead row must already be saved.</summary>
    public async Task<EnrollResult> EnrollAsync(PlatformDbContext db, Guid leadId, Guid? salesProcessId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Enrolling a lead needs a tenant context.");

        var lead = (await db.Database.SqlQuery<LeadState>($"""
                SELECT Id, CustomerId, LeadSourceId, Status, AssignedUserId, BdcUserId
                FROM crm.Lead WITH (UPDLOCK, ROWLOCK)
                WHERE Id = {leadId} AND IsDeleted = 0
                """).ToListAsync(ct)).SingleOrDefault();
        if (lead is null)
            return new EnrollResult(EnrollOutcome.LeadNotFound);
        if (!(lead.Status == nameof(LeadStatus.New) || lead.Status == nameof(LeadStatus.Working)))
            return new EnrollResult(EnrollOutcome.NotEnrollable);

        var active = await db.Set<ProcessEnrollment>()
            .Where(e => e.LeadId == leadId && e.Status == EnrollmentStatus.Active).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);
        if (active is { } existing)
            return new EnrollResult(EnrollOutcome.AlreadyEnrolled, existing);

        var process = await PickProcessAsync(db, lead.LeadSourceId, salesProcessId, ct);
        if (process is null)
            return new EnrollResult(EnrollOutcome.NoProcess);

        // R40: a Paused enrollment (the customer replied or opted out) is replaced: stopped, its open tasks cancelled.
        foreach (var paused in await db.Set<ProcessEnrollment>().Where(e => e.LeadId == leadId && e.Status == EnrollmentStatus.Paused).ToListAsync(ct))
            await StopOneAsync(db, paused, ReenrolledReason, pauseOnly: false, ct);

        var steps = await db.Set<SalesProcessStep>().AsNoTracking().Where(s => s.SalesProcessId == process.Id)
            .OrderBy(s => s.Sequence).ToListAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        var enrollment = new ProcessEnrollment
        {
            TenantId = tenantId, SalesProcessId = process.Id, LeadId = leadId, Status = EnrollmentStatus.Active, EnrolledAt = now,
        };
        db.Add(enrollment);

        var assignee = lead.AssignedUserId ?? lead.BdcUserId;
        foreach (var step in steps.Where(s => !IsAutomated(s)))
        {
            db.Add(new CrmTask
            {
                TenantId = tenantId, AssignedUserId = assignee, Title = Title(step, process.Name), DueAt = now.AddMinutes(step.OffsetMinutes),
                Type = step.StepType, Priority = TaskPriority.Normal, Status = TaskStatus.Open, CustomerId = lead.CustomerId, LeadId = leadId,
                ProcessStepId = step.Id,
            });
        }

        if (steps.FirstOrDefault(IsAutomated) is { } first)
        {
            enrollment.CurrentStepId = first.Id;
            enrollment.CurrentStepDueAt = now.AddMinutes(first.OffsetMinutes);
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.ProcessStepJob, enrollment.Id, enrollment.CurrentStepDueAt.Value, ct);
        }

        LogEnrolled(logger, leadId, enrollment.Id, process.Id, steps.Count(s => !IsAutomated(s)), enrollment.CurrentStepId is not null);
        return new EnrollResult(EnrollOutcome.Enrolled, enrollment.Id);
    }

    /// <summary>
    /// Stops the lead's Active and Paused enrollments, locked with UPDLOCK (so a step job running at the same moment waits, then sees the
    /// stop). The step job is cancelled in both modes.
    /// <list type="bullet">
    /// <item><paramref name="autoOnly"/> (customer reply, opt-out: <see cref="Messaging.IEnrollmentStopper"/>; ruling R40): an Active
    /// enrollment becomes <c>Paused</c>: <c>CurrentStepId</c> cleared, <c>StopReason</c> records why, its tasks stay open (staff still
    /// follow up). An already Paused one is left as it is, and so is an Active one with no automated step left to run (no
    /// <c>CurrentStepId</c>: an all-manual process), which has nothing to pause.</item>
    /// <item>Otherwise (terminal lead or opportunity states, staff stop): Active or Paused, the enrollment becomes <c>Stopped</c> with
    /// <paramref name="reason"/> and its open process tasks become <c>Cancelled</c> (completed ones are kept).</item>
    /// </list>
    /// Changes are tracked; the caller saves. Returns how many enrollments changed.
    /// </summary>
    public async Task<int> StopAsync(PlatformDbContext db, Guid leadId, string reason, bool autoOnly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var stopReason = reason.Trim();
        if (stopReason.Length > MaxStopReasonLength)
            stopReason = stopReason[..MaxStopReasonLength];

        var active = nameof(EnrollmentStatus.Active);
        var paused = nameof(EnrollmentStatus.Paused);
        var enrollments = await db.Set<ProcessEnrollment>()
            .FromSql($"SELECT * FROM crm.ProcessEnrollment WITH (UPDLOCK, ROWLOCK) WHERE LeadId = {leadId} AND Status IN ({active}, {paused})")
            .ToListAsync(ct);
        var changed = 0;
        foreach (var enrollment in enrollments)
        {
            if (autoOnly && enrollment.Status == EnrollmentStatus.Paused)
                continue;
            // Final review: an Active enrollment with no automated step to run (an all-manual process: no CurrentStepId) has nothing
            // to pause; pausing it would only write a misleading note and let a re-enroll replace its tasks.
            if (autoOnly && enrollment.CurrentStepId is null)
                continue;
            await StopOneAsync(db, enrollment, stopReason, autoOnly, ct);
            changed++;
        }

        return changed;
    }

    /// <summary>Pauses (<paramref name="pauseOnly"/>) or stops one tracked enrollment of a lead; see <see cref="StopAsync"/>.</summary>
    private async Task StopOneAsync(PlatformDbContext db, ProcessEnrollment enrollment, string reason, bool pauseOnly, CancellationToken ct)
    {
        var leadId = enrollment.LeadId!.Value;
        var lead = await db.Set<Lead>().AsNoTracking().Where(l => l.Id == leadId).Select(l => new { l.TenantId, l.CustomerId }).SingleAsync(ct);
        await new SqlJobScheduler(db).CancelAsync(CrmEvents.ProcessStepJob, enrollment.Id, ct);
        enrollment.Status = pauseOnly ? EnrollmentStatus.Paused : EnrollmentStatus.Stopped;
        enrollment.StopReason = reason;
        enrollment.CurrentStepId = null;
        enrollment.CurrentStepDueAt = null;
        if (!pauseOnly)
        {
            var processId = enrollment.SalesProcessId;
            var stepIds = db.Set<SalesProcessStep>().IgnoreQueryFilters().Where(s => s.SalesProcessId == processId).Select(s => (Guid?)s.Id);
            var open = await db.Set<CrmTask>()
                .Where(t => t.LeadId == leadId && t.Status == TaskStatus.Open && t.ProcessStepId != null && stepIds.Contains(t.ProcessStepId))
                .ToListAsync(ct);
            foreach (var task in open)
                task.Status = TaskStatus.Cancelled;
        }

        db.Add(new Activity
        {
            // A system note (no Direction): never counted as contact.
            TenantId = lead.TenantId, CustomerId = lead.CustomerId, LeadId = leadId, Kind = ActivityKind.Note, Direction = null,
            Outcome = StoppedOutcome, OccurredAt = time.GetUtcNow().UtcDateTime,
            Body = pauseOnly ? $"Sales process paused (automated steps stopped): {reason}." : $"Sales process stopped: {reason}.",
        });
        LogStopped(logger, leadId, enrollment.Id, pauseOnly);
    }

    private static async Task<SalesProcess?> PickProcessAsync(PlatformDbContext db, Guid leadSourceId, Guid? salesProcessId, CancellationToken ct)
    {
        var processes = db.Set<SalesProcess>().AsNoTracking().Where(p => p.IsActive);
        if (salesProcessId is { } named)
            return await processes.SingleOrDefaultAsync(p => p.Id == named, ct);

        var category = await db.Set<LeadSource>().AsNoTracking().Where(s => s.Id == leadSourceId)
            .Select(s => (LeadSourceCategory?)s.Category).SingleOrDefaultAsync(ct);
        return await processes.Where(p => p.AppliesToSourceCategory == category && category != null)
                   .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).FirstOrDefaultAsync(ct)
               ?? await processes.Where(p => p.AppliesToSourceCategory == null)
                   .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).FirstOrDefaultAsync(ct);
    }

    private static string Title(SalesProcessStep step, string processName)
    {
        var title = string.IsNullOrWhiteSpace(step.Title) ? $"{step.StepType} ({processName})" : step.Title.Trim();
        return title.Length <= MaxTitleLength ? title : title[..MaxTitleLength];
    }

    private sealed record LeadState(Guid Id, Guid CustomerId, Guid LeadSourceId, string Status, Guid? AssignedUserId, Guid? BdcUserId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Lead {LeadId} enrolled ({EnrollmentId}) in sales process {ProcessId}: {TaskCount} task(s), automated steps: {HasAutoSteps}.")]
    private static partial void LogEnrolled(ILogger logger, Guid leadId, Guid enrollmentId, Guid processId, int taskCount, bool hasAutoSteps);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sales process enrollment {EnrollmentId} of lead {LeadId} stopped (paused only: {PausedOnly}).")]
    private static partial void LogStopped(ILogger logger, Guid leadId, Guid enrollmentId, bool pausedOnly);
}
