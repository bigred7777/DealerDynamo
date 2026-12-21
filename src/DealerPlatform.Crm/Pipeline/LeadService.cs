using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Pipeline;

/// <summary>The lead a manual entry made, and how processing treated it (<c>Created</c> or linked <c>Duplicate</c>).</summary>
public sealed record ManualLeadResult(Guid LeadId, LeadProcessingOutcome Outcome);

/// <summary>
/// Staff-side lead changes (Plan 3 Task 9). Scoped: works on the request's <see cref="PlatformDbContext"/>. Callers have already
/// checked the permission code; row scope comes in as the set of rooftops the caller may act at (a lead elsewhere is
/// <see cref="PipelineOutcome.NotFound"/>, so its existence is not revealed). Writes only <c>crm.*</c>, the outbox and scheduled jobs.
/// Never logs personal data.
/// <list type="bullet">
/// <item><b>Manual entry</b> (<see cref="CreateManualAsync"/>, ruling R3): stores the raw payload (format <c>manual</c>, a unique
/// <c>ProviderLeadId = "manual:{guid}"</c> so identical bytes are never deduped to one row) and processes it in the SAME transaction
/// (<c>LeadIntake.AcceptAsync</c> with <c>IntakeOptions.Manual</c>, then <c>LeadProcessor.ProcessAsync</c>), so <c>crm.lead.received</c> is never emitted
/// and the lead exists when the request answers. The unit runs in <see cref="LeadTransaction.RunAsync{T}"/>: a deadlock victim is retried.
/// The signed-in person is passed as the one who entered it: when routing assigns nobody, the lead (and its opportunity) goes to them if
/// they may hold leads at the store (CRM daily work Task 6A, design 6.11), with the same events as a routed lead.</item>
/// <item><b>Status</b> (<see cref="ChangeStatusAsync"/>): <c>New→Working|Bad|Lost</c>, <c>Working→Converted|Bad|Lost</c>,
/// <c>Duplicate→Working</c>; anything else is an invalid transition. <c>Bad</c> and <c>Lost</c> need a reason, kept as a note on
/// the lead's timeline. Leaving the funnel (<c>Converted</c>, <c>Bad</c>, <c>Lost</c>) cancels the first-response job and stops the
/// lead's sales process (Task 13: enrollment <c>Stopped</c>, open process tasks <c>Cancelled</c>, step job cancelled).</item>
/// <item><b>Assign</b> (<see cref="AssignAsync"/>): the target (and BDC user) must be an active user holding <c>lead.write</c> at the
/// lead's rooftop, checked with <see cref="LeadRouter.IsEligibleAsync"/> (tables, not the 60 s permission cache). Enqueues
/// <c>crm.lead.assigned</c> (no separate event for the opportunity). Cascade: see <see cref="AssignAsync"/>.</item>
/// <item><b>First response</b> (<see cref="RecordFirstResponseAsync"/>): see there.</item>
/// </list>
/// Updates carry the caller's <c>If-Match</c> row version into the UPDATE, so a concurrent change is <see cref="PipelineOutcome.Stale"/>.
/// </summary>
public sealed class LeadService(
    PlatformDbContext db, IJobScheduler jobs, LeadIntake intake, LeadProcessor processor, EnrollmentService enrollments, TimeProvider time)
{
    public const int MaxReasonLength = 500;

    private static readonly IReadOnlyDictionary<LeadStatus, LeadStatus[]> Transitions = new Dictionary<LeadStatus, LeadStatus[]>
    {
        [LeadStatus.New] = [LeadStatus.Working, LeadStatus.Bad, LeadStatus.Lost],
        [LeadStatus.Working] = [LeadStatus.Converted, LeadStatus.Bad, LeadStatus.Lost],
        [LeadStatus.Duplicate] = [LeadStatus.Working],
    };

    /// <summary>Whether <paramref name="from"/> → <paramref name="to"/> is an allowed staff transition.</summary>
    public static bool IsAllowed(LeadStatus from, LeadStatus to) => Transitions.TryGetValue(from, out var next) && next.Contains(to);

    /// <summary>
    /// Records manual / phone-up entry for <paramref name="input"/> (<c>RawPayloadId</c>, <c>Version</c> and <c>ProviderLeadId</c> are
    /// set here) and processes it in one transaction, as entered by the context's user (<c>db.Tenant.UserId</c>). The caller has checked the rooftop.
    /// </summary>
    public async Task<ManualLeadResult> CreateManualAsync(LeadReceived input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var providerId = "manual:" + Guid.NewGuid().ToString("N");
        var lead = input with { Version = LeadReceived.CurrentVersion, RawPayloadId = Guid.Empty, ProviderLeadId = providerId };
        var raw = JsonSerializer.SerializeToUtf8Bytes(lead, LeadIntake.ParsedJsonOptions);
        // Task 6A: the signed-in person entering the lead (null under staff "view as", which cannot write here anyway).
        var enteredBy = db.Tenant.UserId;

        return await LeadTransaction.RunAsync(db, async token =>
        {
            var accepted = await intake.AcceptAsync(db, new IntakeInput(lead.RooftopId, "manual", "manual", raw, lead, null, providerId),
                IntakeOptions.Manual, token);
            var processed = await processor.ProcessAsync(db, accepted.Lead!, enteredBy, token);
            return new ManualLeadResult(processed.LeadId, processed.Outcome);
        }, ct);
    }

    /// <summary>
    /// Sets <c>FirstResponseAt</c> once and cancels the <c>crm.lead.first_response_due</c> job. Idempotent: returns true only for the
    /// call that set it; later calls change nothing (the job cancel is repeated, harmlessly). Runs in the CALLER's transaction when
    /// there is one (so an outbound activity or message and its first response commit together) and does not start its own; a lead
    /// that does not exist is simply not updated (false). <paramref name="at"/> is stored as UTC.
    /// </summary>
    public Task<bool> RecordFirstResponseAsync(Guid leadId, DateTime at, CancellationToken ct = default) =>
        RecordFirstResponseAsync(db, jobs, leadId, at, time.GetUtcNow().UtcDateTime, ct);

    /// <summary>
    /// <see cref="RecordFirstResponseAsync(Guid, DateTime, CancellationToken)"/> on a passed-in context and scheduler, for stateless callers
    /// that run in a consumer's or job's transaction (Task 11 message sending). <paramref name="now"/> stamps <c>UpdatedAt</c>.
    /// </summary>
    internal static async Task<bool> RecordFirstResponseAsync(
        PlatformDbContext db, IJobScheduler jobs, Guid leadId, DateTime at, DateTime now, CancellationToken ct)
    {
        var whenUtc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        var actor = db.Tenant.UserId;
        var updated = await db.Set<Lead>().Where(l => l.Id == leadId && l.FirstResponseAt == null)
            .ExecuteUpdateAsync(u => u
                .SetProperty(l => l.FirstResponseAt, whenUtc)
                .SetProperty(l => l.UpdatedAt, now)
                .SetProperty(l => l.UpdatedBy, actor), ct);
        await jobs.CancelAsync(CrmEvents.FirstResponseDueJob, leadId, ct);
        return updated > 0;
    }

    public async Task<PipelineResult> ChangeStatusAsync(
        Guid leadId, byte[] rowVersion, LeadStatus to, string? reason, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        var note = reason?.Trim();
        if (to is LeadStatus.Bad or LeadStatus.Lost && string.IsNullOrEmpty(note))
            return PipelineResult.Invalid("reason", $"A reason is required to mark a lead {to}.");
        if (note is { Length: > MaxReasonLength })
            return PipelineResult.Invalid("reason", $"At most {MaxReasonLength} characters.");

        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                // Reloaded on every attempt: a deadlock retry clears the change tracker. Locked (UPDLOCK, held to commit; R40) before the
                // sales-process stop below, so an enroll of this lead (which locks the lead row too) either commits first and is seen by
                // the stop, or waits and then finds the lead closed.
                var lead = await db.Set<Lead>().FromSql($"SELECT * FROM crm.Lead WITH (UPDLOCK, ROWLOCK) WHERE Id = {leadId}")
                    .SingleOrDefaultAsync(token);
                if (lead is null || !allowedRooftops.Contains(lead.RooftopId))
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                if (!lead.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return PipelineResult.Of(PipelineOutcome.Stale);
                if (!IsAllowed(lead.Status, to))
                    return PipelineResult.Of(PipelineOutcome.InvalidTransition);

                var from = lead.Status;
                lead.Status = to;
                db.Entry(lead).Property(l => l.RowVersion).OriginalValue = rowVersion;
                db.Add(new Activity
                {
                    TenantId = lead.TenantId, CustomerId = lead.CustomerId, LeadId = lead.Id, Kind = ActivityKind.Note,
                    Body = note is null ? $"Status changed from {from} to {to}." : $"Status changed from {from} to {to}: {note}",
                    UserId = db.Tenant.UserId, OccurredAt = time.GetUtcNow().UtcDateTime,
                });
                if (to is LeadStatus.Converted or LeadStatus.Bad or LeadStatus.Lost)
                    await jobs.CancelAsync(CrmEvents.FirstResponseDueJob, lead.Id, token);
                // Task 13: a terminal state (Duplicate is not reachable here, handled defensively) stops the sales process outright.
                if (to is LeadStatus.Converted or LeadStatus.Bad or LeadStatus.Lost or LeadStatus.Duplicate)
                    await enrollments.StopAsync(db, lead.Id, EnrollmentService.LeadStopReason(to), autoOnly: false, token);
                await db.SaveChangesAsync(token);
                return new PipelineResult(PipelineOutcome.Ok, RowVersion: lead.RowVersion);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }

    /// <summary>
    /// Assigns the lead (and its BDC user). Cascade (R31/U3, final review I4) when the salesperson changes: the lead's open opportunity
    /// (not Sold or Lost) and its Open tasks move to the new assignee when they have no owner or the previous assignee owns them; ones
    /// that diverged stay. A BDC-only change moves nothing. Lock order: lead row (UPDLOCK), opportunities, tasks.
    /// </summary>
    public async Task<PipelineResult> AssignAsync(
        Guid leadId, byte[] rowVersion, Guid userId, Guid? bdcUserId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                // Lock order as in ChangeStatusAsync and EnrollmentService (lead row first, UPDLOCK held to commit), then the open
                // opportunity, then the open tasks: an enroll creating tasks for this lead commits first (its tasks are then moved) or waits.
                var lead = await db.Set<Lead>().FromSql($"SELECT * FROM crm.Lead WITH (UPDLOCK, ROWLOCK) WHERE Id = {leadId}")
                    .SingleOrDefaultAsync(token);
                if (lead is null || !allowedRooftops.Contains(lead.RooftopId))
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                if (!lead.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return PipelineResult.Of(PipelineOutcome.Stale);

                var errors = new Dictionary<string, string>(StringComparer.Ordinal);
                if (!await LeadRouter.IsEligibleAsync(db, userId, lead.RooftopId, token))
                    errors["userId"] = "The user must be active and hold lead.write at the lead's rooftop.";
                if (bdcUserId is { } bdc && !await LeadRouter.IsEligibleAsync(db, bdc, lead.RooftopId, token))
                    errors["bdcUserId"] = "The user must be active and hold lead.write at the lead's rooftop.";
                if (errors.Count > 0)
                    return new PipelineResult(PipelineOutcome.Invalid, errors);

                // R31/U3: the lead's open opportunity (not Sold or Lost) follows a reassignment when nobody owns it or the previous
                // assignee does; one that has diverged (someone else was given it) is left alone. A BDC-only change (same salesperson)
                // never touches it.
                var previous = lead.AssignedUserId;
                var moved = false;
                if (previous != userId)
                {
                    var open = await db.Set<Opportunity>().Where(o => o.LeadId == lead.Id && o.Stage != OpportunityStage.Sold && o.Stage != OpportunityStage.Lost)
                        .ToListAsync(token);
                    foreach (var opportunity in open.Where(o => o.SalespersonId is null || o.SalespersonId == previous))
                    {
                        opportunity.SalespersonId = userId;
                        moved = true;
                    }

                    // Final review I4, same rule: the lead's Open tasks (cadence follow-ups made at enrollment, unassigned when routing
                    // found nobody) follow when nobody owns them or the previous assignee does; one handed to someone else stays.
                    var tasks = await db.Set<CrmTask>().Where(t => t.LeadId == lead.Id && t.Status == TaskStatus.Open
                            && (t.AssignedUserId == null || t.AssignedUserId == previous))
                        .OrderBy(t => t.Id).ToListAsync(token);
                    foreach (var task in tasks)
                        task.AssignedUserId = userId;
                }

                lead.AssignedUserId = userId;
                lead.BdcUserId = bdcUserId;
                db.Entry(lead).Property(l => l.RowVersion).OriginalValue = rowVersion;
                db.Outbox.Enqueue(CrmEvents.LeadAssigned,
                    new LeadAssignedEvent(lead.Id, lead.CustomerId, lead.RooftopId, userId, bdcUserId, ActorUserId: db.Tenant.UserId), lead.RooftopId);
                await db.SaveChangesAsync(token);
                return new PipelineResult(PipelineOutcome.Ok, RowVersion: lead.RowVersion, OpportunityMoved: moved);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }
}
