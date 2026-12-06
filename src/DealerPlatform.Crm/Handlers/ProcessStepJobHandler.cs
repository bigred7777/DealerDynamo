using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.ProcessStepJob"/> (refId = <c>crm.ProcessEnrollment</c> id, Plan 3 Task 13): runs the enrollment's current
/// automated step. Runs inside <c>SchedulerHost</c>'s transaction (which saves and commits). Stateless.
/// <list type="number">
/// <item><b>Guard.</b> The enrollment row is read with UPDLOCK (held to commit), so two runs of the job (a lease expiry) take turns; the
/// second sees what the first did. Nothing happens unless the enrollment is still <c>Active</c> (a Paused one never sends) with a
/// <c>CurrentStepId</c>, and that step is due (<c>CurrentStepDueAt</c> ≤ now): an early run (database vs app clock skew, or a stale
/// duplicate claim of an already-advanced enrollment) reschedules the job at the due time and returns (fix round 1, I1). A lead no
/// longer open stops the enrollment outright.</item>
/// <item><b>Send.</b> The step's template goes through <see cref="MessageService.QueueAsync"/> with purpose <c>Automated</c> (ruling R39:
/// a written SMS opt-in with evidence is required, quiet hours apply to email too, an Open possible revocation refuses it) to the lead
/// customer's <i>primary</i> phone or email, with <c>Message.LeadId</c> = the lead. No primary contact point → skipped.</item>
/// <item><b>Outcome.</b> Queued → advance. <c>Deferred</c> (quiet hours) → the same step is rescheduled at the allowed instant
/// (<c>CurrentStepDueAt</c> moves with it).
/// <c>Denied("possible-revocation-pending")</c> → the same step is retried in 24 h (staff may dismiss the flag). Any other refusal
/// (no opt-in, written consent missing, email opted out, no sender address, template unusable, an email that cannot carry its
/// unsubscribe footer because the rooftop has no postal address or the host no signing key: final review I3) → a system note on the lead's timeline
/// (<see cref="SkippedOutcome"/>, reason slug only, <c>Direction = null</c>) and advance.</item>
/// <item><b>Advance.</b> <c>CurrentStepId</c> moves to the next live automated step (by sequence) and the job is rescheduled at its due
/// time, keeping the step spacing after a hold (see <c>AdvanceAsync</c>, R40); with none left the enrollment is <c>Completed</c>. A step deleted or made manual since enrollment is
/// passed over.</item>
/// </list>
/// Logs ids and reason slugs only.
/// </summary>
public sealed partial class ProcessStepJobHandler(
    MessageService messages, EnrollmentService enrollments, TimeProvider time, ILogger<ProcessStepJobHandler> logger) : IScheduledJobHandler
{
    /// <summary><see cref="Activity.Outcome"/> of the timeline note written when an automated step is skipped.</summary>
    public const string SkippedOutcome = "process_step_skipped";

    /// <summary>How long a step refused for an Open possible revocation waits before it is tried again.</summary>
    public static readonly TimeSpan RevocationRetry = TimeSpan.FromHours(24);

    public string Kind => CrmEvents.ProcessStepJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var enrollment = await db.Set<ProcessEnrollment>()
            .FromSql($"SELECT * FROM crm.ProcessEnrollment WITH (UPDLOCK, ROWLOCK) WHERE Id = {job.RefId}")
            .SingleOrDefaultAsync(ct);
        if (enrollment is not { Status: EnrollmentStatus.Active, CurrentStepId: { } stepId, LeadId: { } leadId })
        {
            LogNothingToDo(logger, job.RefId);
            return;
        }

        var lead = await db.Set<Lead>().AsNoTracking().Where(l => l.Id == leadId)
            .Select(l => new { l.CustomerId, l.RooftopId, l.Status }).SingleOrDefaultAsync(ct);
        if (lead is null || lead.Status is not (LeadStatus.New or LeadStatus.Working))
        {
            await enrollments.StopAsync(db, leadId, lead is null ? "lead-gone" : EnrollmentService.LeadStopReason(lead.Status), autoOnly: false, ct);
            return;
        }

        var now = time.GetUtcNow().UtcDateTime;
        var steps = await db.Set<SalesProcessStep>().AsNoTracking().Where(s => s.SalesProcessId == enrollment.SalesProcessId)
            .OrderBy(s => s.Sequence).ToListAsync(ct);
        var step = steps.FirstOrDefault(s => s.Id == stepId);
        if (step is null || !EnrollmentService.IsAutomated(step))
        {
            // Deleted or made manual after enrollment: pass over it (its sequence and offset still place what comes next).
            var passed = step ?? await db.Set<SalesProcessStep>().IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.Id == stepId, ct);
            await AdvanceAsync(db, enrollment, steps, passed?.Sequence ?? int.MaxValue, passed?.OffsetMinutes ?? 0, now, ct);
            return;
        }

        var jobs = new SqlJobScheduler(db);
        var due = enrollment.CurrentStepDueAt ?? enrollment.EnrolledAt.AddMinutes(step.OffsetMinutes);
        if (now < due)
        {
            // I1: an early run (the scheduler claims by the database clock, this compares with the app clock, or a stale duplicate claim)
            // puts the job back at the due time: the host completes the claim after this run, so returning alone would drop the cadence.
            await jobs.ScheduleAsync(Kind, enrollment.Id, due, ct);
            LogNotDue(logger, enrollment.Id, step.Id);
            return;
        }

        var channel = step.StepType == TaskType.Sms ? ContactChannel.Sms : ContactChannel.Email;
        var point = channel == ContactChannel.Sms
            ? await db.Set<CustomerPhone>().AsNoTracking().Where(p => p.CustomerId == lead.CustomerId && p.IsPrimary).OrderBy(p => p.Id)
                .Select(p => p.Number).FirstOrDefaultAsync(ct)
            : await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.CustomerId == lead.CustomerId && e.IsPrimary).OrderBy(e => e.Id)
                .Select(e => e.Address).FirstOrDefaultAsync(ct);
        if (point is null)
        {
            Skip(db, enrollment, lead.CustomerId, step, channel, "no-primary-contact-point", now);
            await AdvanceAsync(db, enrollment, steps, step.Sequence, step.OffsetMinutes, now, ct);
            return;
        }

        var result = await messages.QueueAsync(db,
            new SendMessageInput(lead.CustomerId, lead.RooftopId, channel, point, step.MessageTemplateId, null, null, leadId),
            MessagePurpose.Automated, new HashSet<Guid> { lead.RooftopId }, ct);
        switch (result.Outcome)
        {
            case QueueOutcome.Queued:
                LogSent(logger, enrollment.Id, step.Id, result.MessageId);
                await AdvanceAsync(db, enrollment, steps, step.Sequence, step.OffsetMinutes, now, ct);
                return;
            case QueueOutcome.Deferred when result.NotBeforeUtc is { } notBefore:
                enrollment.CurrentStepDueAt = notBefore;
                await jobs.ScheduleAsync(Kind, enrollment.Id, notBefore, ct);
                LogRescheduled(logger, enrollment.Id, step.Id, MessageService.QuietHoursReason, notBefore);
                return;
            case QueueOutcome.Denied when result.Reason == ConsentPolicy.PossibleRevocationPending:
                enrollment.CurrentStepDueAt = now + RevocationRetry;
                await jobs.ScheduleAsync(Kind, enrollment.Id, now + RevocationRetry, ct);
                LogRescheduled(logger, enrollment.Id, step.Id, ConsentPolicy.PossibleRevocationPending, now + RevocationRetry);
                return;
            default:
                Skip(db, enrollment, lead.CustomerId, step, channel, Reason(result), now);
                await AdvanceAsync(db, enrollment, steps, step.Sequence, step.OffsetMinutes, now, ct);
                return;
        }
    }

    /// <summary>A slug for a refusal: the consent reason, or the outcome (with the invalid field names, never their messages or values).</summary>
    private static string Reason(QueueResult result) => result.Outcome switch
    {
        QueueOutcome.Denied => result.Reason ?? "denied",
        QueueOutcome.NoSenderAddress => "no-sender-address",
        QueueOutcome.NotFound => "not-found",
        QueueOutcome.Invalid => "invalid (" + string.Join(", ", result.Errors?.Keys.Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>()) + ")",
        QueueOutcome.Deferred => MessageService.QuietHoursReason,
        QueueOutcome.FooterUnavailable => result.Reason ?? "footer-unavailable",
        _ => result.Outcome.ToString().ToLowerInvariant(),
    };

    private void Skip(PlatformDbContext db, ProcessEnrollment enrollment, Guid customerId, SalesProcessStep step, ContactChannel channel, string reason, DateTime now)
    {
        db.Add(new Activity
        {
            // A system note (R39): no Direction, so it is never counted as contact with the customer.
            TenantId = enrollment.TenantId, CustomerId = customerId, LeadId = enrollment.LeadId, Kind = ActivityKind.Note, Direction = null,
            Outcome = SkippedOutcome, OccurredAt = now,
            Body = $"Sales process step {step.Sequence} ({channel}) was not sent automatically: {reason}.",
        });
        LogSkipped(logger, enrollment.Id, step.Id, reason);
    }

    /// <summary>
    /// Moves to the next automated step after <paramref name="afterSequence"/> and schedules it, or completes the enrollment. The next step
    /// is due at <c>EnrolledAt + its offset</c> while that is still ahead; once that time has come (the current step was held by quiet
    /// hours or a possible revocation, R40) it is due <c>its offset − <paramref name="afterOffset"/></c> minutes after now, the time the
    /// current step actually ran, so the cadence keeps its spacing instead of firing the overdue steps back to back.
    /// </summary>
    private async Task AdvanceAsync(
        PlatformDbContext db, ProcessEnrollment enrollment, List<SalesProcessStep> steps, int afterSequence, int afterOffset, DateTime now,
        CancellationToken ct)
    {
        var next = steps.FirstOrDefault(s => s.Sequence > afterSequence && EnrollmentService.IsAutomated(s));
        if (next is null)
        {
            enrollment.CurrentStepId = null;
            enrollment.CurrentStepDueAt = null;
            enrollment.Status = EnrollmentStatus.Completed;
            LogCompleted(logger, enrollment.Id);
            return;
        }

        var nominal = enrollment.EnrolledAt.AddMinutes(next.OffsetMinutes);
        var due = nominal > now ? nominal : now.AddMinutes(Math.Max(0, next.OffsetMinutes - afterOffset));
        enrollment.CurrentStepId = next.Id;
        enrollment.CurrentStepDueAt = due;
        await new SqlJobScheduler(db).ScheduleAsync(Kind, enrollment.Id, due, ct);
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Process step job for enrollment {EnrollmentId}: not active or no current step; nothing to do.")]
    private static partial void LogNothingToDo(ILogger logger, Guid enrollmentId);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Enrollment {EnrollmentId}: step {StepId} is not due yet; rescheduled at its due time.")]
    private static partial void LogNotDue(ILogger logger, Guid enrollmentId, Guid stepId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrollment {EnrollmentId}: step {StepId} queued message {MessageId}.")]
    private static partial void LogSent(ILogger logger, Guid enrollmentId, Guid stepId, Guid? messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrollment {EnrollmentId}: step {StepId} rescheduled ({Reason}) to {DueAt:O}.")]
    private static partial void LogRescheduled(ILogger logger, Guid enrollmentId, Guid stepId, string reason, DateTime dueAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrollment {EnrollmentId}: step {StepId} skipped: {Reason}.")]
    private static partial void LogSkipped(ILogger logger, Guid enrollmentId, Guid stepId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrollment {EnrollmentId} completed its automated steps.")]
    private static partial void LogCompleted(ILogger logger, Guid enrollmentId);
}
