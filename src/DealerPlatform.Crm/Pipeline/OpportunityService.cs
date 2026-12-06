using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Pipeline;

/// <summary>
/// Staff-side opportunity changes (Plan 3 Task 9). Scoped. Like <see cref="LeadService"/>, row scope arrives as the rooftops the
/// caller may act at and the row version as the caller's <c>If-Match</c>.
/// <para>
/// <b>Stage rules.</b> From an open stage (<c>New → Contacted → AppointmentSet → Showed → Demo → WriteUp</c>) the opportunity moves
/// forward to any later open stage (skipping is fine), or to <c>Lost</c> with a reason (<c>ClosedAt</c> set to now). <c>Sold</c> is
/// never set here (<see cref="PipelineOutcome.SoldViaDealBooking"/>; booking a deal does it, Plan 5). A <c>Lost</c> opportunity can
/// only be reopened to <c>Contacted</c>, which needs <c>lead.assign</c> at its rooftop (<c>reopenRooftops</c>) and clears
/// <c>ClosedAt</c> and the lost reason. Everything else is an invalid transition. Each move enqueues
/// <c>crm.opportunity.status_changed</c> in the same save. Moving to <c>Lost</c> also stops the lead's sales process (Task 13).
/// </para>
/// </summary>
public sealed class OpportunityService(PlatformDbContext db, EnrollmentService enrollments, TimeProvider time)
{
    public const int MaxLostReasonLength = 200;

    public async Task<PipelineResult> ChangeStageAsync(
        Guid opportunityId, byte[] rowVersion, OpportunityStage to, string? lostReason, DateOnly? expectedCloseDate,
        IReadOnlySet<Guid> allowedRooftops, IReadOnlySet<Guid> reopenRooftops, CancellationToken ct)
    {
        try
        {
            // One transaction (R40): a Lost move also stops the lead's sales process, which cancels a scheduled job (SQL run at once), so
            // both commit together. LeadTransaction joins a caller's transaction, or owns one and retries a deadlock victim (1205).
            return await LeadTransaction.RunAsync(db, token => ChangeStageInTransactionAsync(
                opportunityId, rowVersion, to, lostReason, expectedCloseDate, allowedRooftops, reopenRooftops, token), ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }

    private async Task<PipelineResult> ChangeStageInTransactionAsync(
        Guid opportunityId, byte[] rowVersion, OpportunityStage to, string? lostReason, DateOnly? expectedCloseDate,
        IReadOnlySet<Guid> allowedRooftops, IReadOnlySet<Guid> reopenRooftops, CancellationToken ct)
    {
        var reason = lostReason?.Trim();
        // Reloaded on every attempt: a deadlock retry clears the change tracker.
        var opp = await db.Set<Opportunity>().SingleOrDefaultAsync(o => o.Id == opportunityId, ct);
        if (opp is null || !allowedRooftops.Contains(opp.RooftopId))
            return PipelineResult.Of(PipelineOutcome.NotFound);
        if (!opp.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return PipelineResult.Of(PipelineOutcome.Stale);
        if (to == OpportunityStage.Sold)
            return PipelineResult.Of(PipelineOutcome.SoldViaDealBooking);

        var from = opp.Stage;
        var now = time.GetUtcNow().UtcDateTime;
        if (from == OpportunityStage.Lost)
        {
            if (to != OpportunityStage.Contacted)
                return PipelineResult.Of(PipelineOutcome.InvalidTransition);
            if (!reopenRooftops.Contains(opp.RooftopId))
                return PipelineResult.Of(PipelineOutcome.Forbidden);
            opp.ClosedAt = null;
            opp.LostReason = null;
        }
        else if (from == OpportunityStage.Sold)
        {
            return PipelineResult.Of(PipelineOutcome.InvalidTransition);
        }
        else if (to == OpportunityStage.Lost)
        {
            if (string.IsNullOrEmpty(reason))
                return PipelineResult.Invalid("lostReason", "A reason is required to mark an opportunity Lost.");
            if (reason.Length > MaxLostReasonLength)
                return PipelineResult.Invalid("lostReason", $"At most {MaxLostReasonLength} characters.");
            opp.LostReason = reason;
            opp.ClosedAt = now;
        }
        else if (to <= from)
        {
            return PipelineResult.Of(PipelineOutcome.InvalidTransition);
        }

        opp.Stage = to;
        if (expectedCloseDate is { } expected)
            opp.ExpectedCloseDate = expected;
        db.Entry(opp).Property(o => o.RowVersion).OriginalValue = rowVersion;
        db.Outbox.Enqueue(CrmEvents.OpportunityStatusChanged,
            new OpportunityStatusChangedEvent(opp.Id, opp.CustomerId, opp.RooftopId, from.ToString(), to.ToString(), opp.SalespersonId), opp.RooftopId);
        // Task 13: a Lost opportunity stops its lead's sales process.
        if (to == OpportunityStage.Lost && opp.LeadId is { } leadId)
            await enrollments.StopAsync(db, leadId, EnrollmentService.OpportunityLostReason, autoOnly: false, ct);
        await db.SaveChangesAsync(ct);
        return new PipelineResult(PipelineOutcome.Ok, RowVersion: opp.RowVersion);
    }

    /// <summary>Assigns the salesperson (active, <c>lead.write</c> at the opportunity's rooftop) and optionally a manager (an active user of the tenant).</summary>
    public async Task<PipelineResult> AssignAsync(
        Guid opportunityId, byte[] rowVersion, Guid salespersonId, Guid? managerId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        var opp = await db.Set<Opportunity>().SingleOrDefaultAsync(o => o.Id == opportunityId, ct);
        if (opp is null || !allowedRooftops.Contains(opp.RooftopId))
            return PipelineResult.Of(PipelineOutcome.NotFound);
        if (!opp.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return PipelineResult.Of(PipelineOutcome.Stale);

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!await LeadRouter.IsEligibleAsync(db, salespersonId, opp.RooftopId, ct))
            errors["salespersonId"] = "The user must be active and hold lead.write at the opportunity's rooftop.";
        if (managerId is { } manager && !await db.Set<Data.Platform.User>().AnyAsync(u => u.Id == manager && u.Status == Data.Platform.UserStatus.Active, ct))
            errors["managerId"] = "No such active user.";
        if (errors.Count > 0)
            return new PipelineResult(PipelineOutcome.Invalid, errors);

        opp.SalespersonId = salespersonId;
        opp.ManagerId = managerId;
        db.Entry(opp).Property(o => o.RowVersion).OriginalValue = rowVersion;
        return await SaveAsync(opp, ct);
    }

    private async Task<PipelineResult> SaveAsync(Opportunity opp, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return new PipelineResult(PipelineOutcome.Ok, RowVersion: opp.RowVersion);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }
}
