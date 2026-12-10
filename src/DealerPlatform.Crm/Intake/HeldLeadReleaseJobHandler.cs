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
/// first (<c>ReceivedAt</c>, then <c>Id</c>; index <c>IX_LeadRawPayload_Held</c>), locked <c>UPDLOCK</c>, are moved to <c>Received</c>
/// (reconcile counter reset, <c>ReleasedAt</c> set to now: final review C2, the lead's first-response clock starts there),
/// <c>crm.lead.received</c> is enqueued from <c>ParsedJson</c> in that order, and each gets its <see cref="CrmEvents.ReconcileJob"/>
/// <see cref="LeadReconcileJobHandler.Interval"/> on, exactly as intake does for a new lead. If more held rows remain, the job
/// reschedules itself due now.
/// </para>
/// <para>
/// Idempotent: the batch is locked and only <c>Held</c> rows are taken (the UPDATE is guarded too), and everything commits with the host's transaction or not at
/// all, so a run repeated after a lost lease finds the released rows no longer held; an extra <c>crm.lead.received</c> is harmless
/// anyway (processing answers <c>AlreadyProcessed</c>). A held row always has <c>ParsedJson</c> (only parsed leads are held); one without
/// is not selected. A held row whose <c>ParsedJson</c> cannot be read back as a <c>LeadReceived</c> at all (malformed for the type or with no
/// person; an older contract version that still deserializes is released, Plan 5 Task 5) is set aside in the
/// same UPDATE pattern: moved to <c>Rejected</c> with <see cref="UnreadableReason"/> (its bytes stay in <c>Payload</c>, so an operator can
/// reprocess it), with a warning carrying its id only. Every run therefore moves every row it selected out of <c>Held</c>, so a run
/// always makes progress and "more remain" never repeats over the same rows. A held inbound message (<c>Source</c>
/// <c>inbound-sms</c>/<c>inbound-email</c>) is released like any other lead; the consumer attaches its message
/// (<see cref="LeadReceivedHandler"/>). Logs ids and counts only. Scoped.
/// </para>
/// </summary>
public sealed partial class HeldLeadReleaseJobHandler(TimeProvider time, ILogger<HeldLeadReleaseJobHandler> logger) : IScheduledJobHandler
{
    /// <summary>Held leads released per run.</summary>
    public const int BatchSize = 200;

    /// <summary>The reject reason of a held row whose <c>ParsedJson</c> cannot be read back (a fixed code).</summary>
    public const string UnreadableReason = "unreadable-parsed-json";

    private static readonly JsonSerializerOptions Json = new(IntegrationEvent.JsonOptions) { Converters = { new JsonStringEnumConverter() } };

    public string Kind => CrmEvents.ReleaseHeldLeadsJob;

    /// <summary>Test seam (final review C4): awaited inside the run's transaction right after the held batch was read and locked.</summary>
    internal Func<CancellationToken, Task>? AfterSelect { get; set; }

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

        // One more than a batch, to know whether to come back.
        var rows = await db.Database.SqlQuery<HeldRow>(BatchQuery(tenantId)).ToListAsync(ct);
        if (AfterSelect is { } afterSelect)
            await afterSelect(ct);
        var taken = rows.Take(BatchSize).Select(r => (r.Id, Lead: Read(r.ParsedJson))).ToList();
        var batch = taken.Where(r => r.Lead is not null).ToList();
        var unreadable = taken.Where(r => r.Lead is null).Select(r => r.Id).ToList();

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
                // Final review C2 (ruling R13): the lead's first-response clock starts at its release.
                .SetProperty(r => r.ReleasedAt, now)
                .SetProperty(r => r.UpdatedAt, now)
                .SetProperty(r => r.UpdatedBy, actor), ct);
        if (unreadable.Count > 0)
        {
            // Out of Held, so they are never selected again (no reschedule loop over rows that cannot be released).
            await db.Set<LeadRawPayload>().Where(r => unreadable.Contains(r.Id) && r.ProcessingStatus == heldStatus)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Rejected)
                    .SetProperty(r => r.RejectReason, UnreadableReason)
                    .SetProperty(r => r.UpdatedAt, now)
                    .SetProperty(r => r.UpdatedBy, actor), ct);
            foreach (var id in unreadable)
                LogUnreadable(logger, id, tenantId, UnreadableReason);
        }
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

    /// <summary>
    /// The held lead, or null only when its JSON truly cannot be read as one (malformed for the type, or without the person every lead
    /// has). Any version that still deserializes is released (fix round 1): a lead held under an older contract version is never set
    /// aside; the consumer decides what it can process.
    /// </summary>
    private static LeadReceived? Read(string parsedJson)
    {
        try
        {
            return JsonSerializer.Deserialize<LeadReceived>(parsedJson, Json) is { Person: not null } lead ? lead : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Held raw lead payload {RawPayloadId} of tenant {TenantId} cannot be released: its parsed lead is unreadable; set aside as rejected ({Reason}).")]
    private static partial void LogUnreadable(ILogger logger, Guid rawPayloadId, Guid tenantId, string reason);

    internal sealed record HeldRow(Guid Id, string ParsedJson);

    /// <summary>The table hints of the batch read: the rows stay locked until the run commits.</summary>
    internal const string LockHints = "UPDLOCK, ROWLOCK";

    /// <summary>
    /// The batch read (one more row than <see cref="BatchSize"/>, oldest first). The tenant is a parameter; the status is NOT
    /// (Plan 6 Task 2): SQL Server matches the filtered index <c>IX_LeadRawPayload_Held</c> (filter <c>ProcessingStatus = N'Held'</c>) only to
    /// a predicate that states the same literal, never to a parameter. <paramref name="tableHints"/> is a test seam (a test adds an index hint
    /// to prove the index can serve the query); production always uses <see cref="LockHints"/>.
    /// </summary>
    internal static FormattableString BatchQuery(Guid tenantId, string tableHints = LockHints) =>
        System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
            SELECT TOP ({{BatchSize + 1}}) Id, ParsedJson
            FROM crm.LeadRawPayload WITH ({{tableHints}})
            WHERE TenantId = {0} AND ProcessingStatus = N'Held' AND IsDeleted = 0 AND ParsedJson IS NOT NULL
            ORDER BY ReceivedAt, Id
            """, tenantId);
}
