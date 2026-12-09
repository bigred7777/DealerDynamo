using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.FirstResponseDueJob"/> (refId = lead id), scheduled by lead processing at <c>ReceivedAt</c> + the SLA (a lead
/// released from Held: its release + the SLA, final review C2). When
/// the lead still has no <c>FirstResponseAt</c> and is still open (<c>New</c> or <c>Working</c>: a lead already marked bad, lost or
/// converted needs no alarm), it enqueues <c>crm.lead.sla_breached</c> <c>{leadId, rooftopId, assignedUserId}</c> and records a timeline
/// note with <see cref="Activity.Outcome"/> <see cref="BreachedOutcome"/>.
/// <para>
/// Idempotent: that note is the marker, checked under an UPDLOCK on the lead row (R25), so even two concurrent runs emit one event. A job run again (its worker died after the commit, before completing it) finds the note and
/// does nothing. A lead that no longer exists (or is soft-deleted) is ignored.
/// </para>
/// Runs inside <c>SchedulerHost</c>'s transaction (which saves and commits). Scoped.
/// </summary>
public sealed class LeadSlaJobHandler(TimeProvider time) : IScheduledJobHandler
{
    public const string BreachedOutcome = "sla_breached";

    public string Kind => CrmEvents.FirstResponseDueJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        // R25: the lead row is locked first (UPDLOCK, held until the host commits), so two runs of this job at once take turns and the
        // second sees the first one's marker note.
        var lead = (await db.Database.SqlQuery<LeadState>($"""
                SELECT Id, TenantId, RooftopId, CustomerId, AssignedUserId, FirstResponseAt, Status
                FROM crm.Lead WITH (UPDLOCK, ROWLOCK)
                WHERE Id = {job.RefId} AND IsDeleted = 0
                """).ToListAsync(ct)).SingleOrDefault();
        if (lead is null || lead.FirstResponseAt is not null
            || !(lead.Status == nameof(LeadStatus.New) || lead.Status == nameof(LeadStatus.Working)))
            return;

        var announced = await db.Set<Activity>()
            .AnyAsync(a => a.LeadId == lead.Id && a.Kind == ActivityKind.Note && a.Outcome == BreachedOutcome, ct);
        if (announced)
            return;

        db.Add(new Activity
        {
            TenantId = lead.TenantId, CustomerId = lead.CustomerId, LeadId = lead.Id, Kind = ActivityKind.Note, Outcome = BreachedOutcome,
            Body = "The first-response deadline passed without a response.", OccurredAt = time.GetUtcNow().UtcDateTime,
        });
        db.Outbox.Enqueue(CrmEvents.LeadSlaBreached, new LeadSlaBreachedEvent(lead.Id, lead.RooftopId, lead.AssignedUserId), lead.RooftopId);
    }

    private sealed record LeadState(
        Guid Id, Guid TenantId, Guid RooftopId, Guid CustomerId, Guid? AssignedUserId, DateTime? FirstResponseAt, string Status);
}
