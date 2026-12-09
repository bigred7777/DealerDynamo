using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.ReconcileJob"/> (refId = raw payload id), scheduled by <c>LeadIntake</c> 15 minutes after it enqueued
/// <c>crm.lead.received</c> (R24). It catches a lead whose event was lost or keeps failing, so no stored lead stays unprocessed silently.
/// <list type="bullet">
/// <item>Raw payload missing, <c>Processed</c>, <c>Rejected</c> or <c>Held</c>: nothing to do (no re-enqueue, no reschedule, no log). A
/// held lead (Plan 5 Task 4) waits for its dealer's reactivation; <c>HeldLeadReleaseJobHandler</c> schedules a fresh reconcile when it
/// releases it.</item>
/// <item>Still <c>Received</c> and re-enqueued fewer than <see cref="MaxReenqueues"/> times: increments
/// <c>ReconcileAttempts</c>, enqueues <c>crm.lead.received</c> again from <c>LeadRawPayload.ParsedJson</c> (the exact lead intake
/// enqueued, kept so no re-parse is needed; every format works the same), logs at Error and reschedules itself
/// <see cref="Interval"/> later.</item>
/// <item>Already re-enqueued <see cref="MaxReenqueues"/> times (or no <c>ParsedJson</c>): logs Critical "lead stuck" and stops
/// (no reschedule) for an operator.</item>
/// </list>
/// <para>
/// Idempotent: the raw row is locked (<c>UPDLOCK</c>) and its status and counter decide; everything (counter, event, reschedule)
/// commits with the host's transaction or not at all. A rescheduled job has a new due time and a cleared lease, so a worker that dies
/// after the commit cannot run the same reconcile twice; and an extra <c>crm.lead.received</c> is harmless anyway, because processing
/// locks the raw row and answers <c>AlreadyProcessed</c> once it is <c>Processed</c>. Logs ids only. Scoped.
/// </para>
/// </summary>
public sealed class LeadReconcileJobHandler(TimeProvider time, ILogger<LeadReconcileJobHandler> logger) : IScheduledJobHandler
{
    public const int MaxReenqueues = 3;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    private static readonly JsonSerializerOptions Json = new(IntegrationEvent.JsonOptions) { Converters = { new JsonStringEnumConverter() } };

    public string Kind => CrmEvents.ReconcileJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var raw = (await db.Database.SqlQuery<RawState>($"""
                SELECT ProcessingStatus, ReconcileAttempts, ParsedJson
                FROM crm.LeadRawPayload WITH (UPDLOCK, ROWLOCK)
                WHERE Id = {job.RefId} AND IsDeleted = 0
                """).ToListAsync(ct)).SingleOrDefault();
        // Only Received is unfinished business here: Held (account not active) is released, not reconciled.
        if (raw is null || raw.ProcessingStatus != nameof(LeadRawPayloadStatus.Received))
            return;

        var lead = raw.ParsedJson is null ? null : JsonSerializer.Deserialize<LeadReceived>(raw.ParsedJson, Json);
        if (lead is null || raw.ReconcileAttempts >= MaxReenqueues)
        {
            logger.LogCritical(
                "Lead stuck: raw lead payload {RawPayloadId} of tenant {TenantId} is still Received after {Attempts} re-enqueues; giving up, needs an operator.",
                job.RefId, job.TenantId, raw.ReconcileAttempts);
            return;
        }

        var attempt = raw.ReconcileAttempts + 1;
        var now = time.GetUtcNow().UtcDateTime;
        var actor = db.Tenant.UserId;
        await db.Set<LeadRawPayload>().Where(r => r.Id == job.RefId).ExecuteUpdateAsync(u => u
            .SetProperty(r => r.ReconcileAttempts, attempt)
            .SetProperty(r => r.UpdatedAt, now)
            .SetProperty(r => r.UpdatedBy, actor), ct);
        db.Outbox.Enqueue(LeadReceived.RoutingKey, lead, lead.RooftopId);
        await new SqlJobScheduler(db).ScheduleAsync(Kind, job.RefId, now + Interval, ct);
        logger.LogError(
            "Raw lead payload {RawPayloadId} of tenant {TenantId} at rooftop {RooftopId} was still Received at its reconcile time; re-enqueued crm.lead.received (attempt {Attempt} of {Max}).",
            job.RefId, job.TenantId, lead.RooftopId, attempt, MaxReenqueues);
    }

    private sealed record RawState(string ProcessingStatus, int ReconcileAttempts, string? ParsedJson);
}
