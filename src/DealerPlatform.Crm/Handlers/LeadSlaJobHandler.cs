using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.FirstResponseDueJob"/> (refId = lead id), scheduled by lead processing at <c>ReceivedAt</c> + the SLA. When
/// the lead still has no <c>FirstResponseAt</c> and is still open (<c>New</c> or <c>Working</c>: a lead already marked bad, lost or
/// converted needs no alarm), it enqueues <c>crm.lead.sla_breached</c> <c>{leadId, rooftopId, assignedUserId}</c> and records a timeline
/// note with <see cref="Activity.Outcome"/> <see cref="BreachedOutcome"/>.
/// <para>
/// Idempotent: that note is the marker. A job run again (its worker died after the commit, before completing it) finds the note and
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
        var lead = await db.Set<Lead>().AsNoTracking()
            .Where(l => l.Id == job.RefId)
            .Select(l => new { l.Id, l.TenantId, l.RooftopId, l.CustomerId, l.AssignedUserId, l.FirstResponseAt, l.Status })
            .SingleOrDefaultAsync(ct);
        if (lead is null || lead.FirstResponseAt is not null || lead.Status is not (LeadStatus.New or LeadStatus.Working))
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
}
