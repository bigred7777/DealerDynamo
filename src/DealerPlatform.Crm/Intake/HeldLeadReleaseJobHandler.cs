using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Intake;

/// <summary>
/// Job <see cref="CrmEvents.ReleaseHeldLeadsJob"/> (refId = tenant id, Plan 5 Task 4): releases the leads <see cref="LeadIntake"/> and
/// <see cref="LeadReceivedHandler"/> stored <see cref="LeadRawPayloadStatus.Held"/> while the dealer was not active. Scheduled by
/// <c>POST /ops/tenants/{id}/status</c> after a change to Trial or Active (scheduling it again only moves its due time).
/// <para>
/// One run, in the host's transaction: the tenant's status is read first with a shared lock held until commit
/// (<see cref="LeadIntake.TenantStatusLockedAsync"/>, the same lock and order as intake and the consumer). Not active: nothing is done
/// and nothing rescheduled (the next reactivation schedules the job again). Active: up to <see cref="BatchSize"/> held rows, oldest
/// first (<c>ReceivedAt</c>, then <c>Id</c>), locked <c>UPDLOCK</c>, are moved to <c>Received</c> (reconcile counter reset),
/// <c>crm.lead.received</c> is enqueued from <c>ParsedJson</c> in that order, and each gets its <see cref="CrmEvents.ReconcileJob"/>
/// <see cref="LeadReconcileJobHandler.Interval"/> on, exactly as intake does for a new lead. If more held rows remain, the job
/// reschedules itself due now.
/// </para>
/// <para>
/// Idempotent: the batch is locked and only <c>Held</c> rows are taken (the UPDATE is guarded too), and everything commits with the host's transaction or not at
/// all, so a run repeated after a lost lease finds the released rows no longer held; an extra <c>crm.lead.received</c> is harmless
/// anyway (processing answers <c>AlreadyProcessed</c>). A held row always has <c>ParsedJson</c> (only parsed leads are held); one without
/// is skipped. Logs ids and counts only. Scoped.
/// </para>
/// </summary>
public sealed class HeldLeadReleaseJobHandler(TimeProvider time, ILogger<HeldLeadReleaseJobHandler> logger) : IScheduledJobHandler
{
    /// <summary>Held leads released per run.</summary>
    public const int BatchSize = 200;

    private static readonly JsonSerializerOptions Json = new(IntegrationEvent.JsonOptions) { Converters = { new JsonStringEnumConverter() } };

    public string Kind => CrmEvents.ReleaseHeldLeadsJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The release job needs a tenant context.");

        var status = await LeadIntake.TenantStatusLockedAsync(db, tenantId, ct);
        if (!TenantAvailability.IsActive(status))
        {
            logger.LogInformation("Held leads of tenant {TenantId} not released: the tenant is {Status}.", tenantId, status);
            return;
        }

        var held = nameof(LeadRawPayloadStatus.Held);
        // One more than a batch, to know whether to come back.
        var rows = await db.Database.SqlQuery<HeldRow>($"""
                SELECT TOP ({BatchSize + 1}) Id, ParsedJson
                FROM crm.LeadRawPayload WITH (UPDLOCK, ROWLOCK)
                WHERE TenantId = {tenantId} AND ProcessingStatus = {held} AND IsDeleted = 0 AND ParsedJson IS NOT NULL
                ORDER BY ReceivedAt, Id
                """).ToListAsync(ct);
        var batch = rows.Take(BatchSize)
            .Select(r => (r.Id, Lead: JsonSerializer.Deserialize<LeadReceived>(r.ParsedJson, Json)))
            .Where(r => r.Lead is not null).ToList();

        var now = time.GetUtcNow().UtcDateTime;
        var actor = db.Tenant.UserId;
        var scheduler = new SqlJobScheduler(db);
        var heldStatus = LeadRawPayloadStatus.Held;
        var ids = batch.Select(r => r.Id).ToList();
        // The rows are locked above; the status guard keeps the UPDATE correct on its own anyway.
        await db.Set<LeadRawPayload>().Where(r => ids.Contains(r.Id) && r.ProcessingStatus == heldStatus)
            .ExecuteUpdateAsync(u => u
                .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Received)
                .SetProperty(r => r.ReconcileAttempts, 0)
                .SetProperty(r => r.UpdatedAt, now)
                .SetProperty(r => r.UpdatedBy, actor), ct);
        // Arrival order: the events are written in the batch's order (ReceivedAt, Id).
        foreach (var (id, lead) in batch)
        {
            db.Outbox.Enqueue(LeadReceived.RoutingKey, lead!, lead!.RooftopId);
            await scheduler.ScheduleAsync(CrmEvents.ReconcileJob, id, now + LeadReconcileJobHandler.Interval, ct);
        }

        var more = rows.Count > BatchSize;
        if (more)
            await scheduler.ScheduleAsync(Kind, job.RefId, now, ct);
        logger.LogInformation("Released {Released} held leads of tenant {TenantId}{More}.", batch.Count, tenantId, more ? "; more remain, rescheduled" : "");
    }

    private sealed record HeldRow(Guid Id, string ParsedJson);
}
