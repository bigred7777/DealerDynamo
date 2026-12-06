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

    /// <summary>Open stages (everything but <c>Sold</c> and <c>Lost</c>); their order is the enum order.</summary>
    public static bool IsOpen(OpportunityStage stage) => stage is not (OpportunityStage.Sold or OpportunityStage.Lost);

    /// <summary>A forward move between open stages (skipping is fine): the only stage change allowed from an open stage, besides <c>Lost</c>.</summary>
    public static bool IsForward(OpportunityStage from, OpportunityStage to) => IsOpen(from) && IsOpen(to) && to > from;

    /// <summary>
    /// A new opportunity (added to <paramref name="db"/>, not saved): the one creation path, used by lead processing (Task 7, at
    /// <c>New</c>) and showroom visits (Task 14, at <c>Showed</c>). Creating emits no event, as lead processing never did. The key comes
    /// from EF's sequential GUID generator, assigned by <c>Add</c>, so <see cref="Data.Common.Entity.Id"/> is readable on return.
    /// </summary>
    public static Opportunity Create(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, Guid customerId, Guid? leadId, OpportunityStage stage, Guid? salespersonId)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!IsOpen(stage))
            throw new ArgumentException("A new opportunity starts at an open stage.", nameof(stage));
        var opportunity = new Opportunity
        {
            TenantId = tenantId, RooftopId = rooftopId, CustomerId = customerId, LeadId = leadId, Stage = stage,
            SalespersonId = salespersonId,
        };
        db.Add(opportunity);
        return opportunity;
    }

    /// <summary>
    /// Showroom visits (Task 14), inside the CALLER's transaction (which has locked the up queue and the customer row first): the
    /// opportunity a visit belongs to, locked (UPDLOCK) so a concurrent stage change waits. With <paramref name="opportunityId"/>, that
    /// opportunity, which must be open and the customer's at the rooftop (<c>Found = false</c> otherwise: the caller answers 400 before
    /// changing anything). Without, the customer's newest open opportunity at the rooftop, or null (<see cref="ApplyVisit"/> creates one).
    /// </summary>
    public async Task<(bool Found, Opportunity? Opportunity)> FindForVisitAsync(
        Guid customerId, Guid rooftopId, Guid? opportunityId, CancellationToken ct)
    {
        var sold = nameof(OpportunityStage.Sold);
        var lost = nameof(OpportunityStage.Lost);
        var open = db.Set<Opportunity>().FromSql($"""
            SELECT * FROM crm.Opportunity WITH (UPDLOCK, ROWLOCK)
            WHERE CustomerId = {customerId} AND RooftopId = {rooftopId} AND Stage NOT IN ({sold}, {lost})
            """);
        if (opportunityId is { } id)
        {
            var chosen = await open.SingleOrDefaultAsync(o => o.Id == id, ct);
            return (chosen is not null, chosen);
        }

        return (true, await open.OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).FirstOrDefaultAsync(ct));
    }

    /// <summary>
    /// A showroom visit's effect on <paramref name="existing"/> (from <see cref="FindForVisitAsync"/>): an opportunity before
    /// <c>Showed</c> moves forward to it (<c>crm.opportunity.status_changed</c>); one at or past it stays where it is, never moved
    /// backwards; with none, a new one is created at <c>Showed</c>. An unowned opportunity takes the visit's salesperson.
    /// </summary>
    public Opportunity ApplyVisit(Opportunity? existing, Guid tenantId, Guid customerId, Guid rooftopId, Guid? salespersonId)
    {
        if (existing is null)
            return Create(db, tenantId, rooftopId, customerId, null, OpportunityStage.Showed, salespersonId);
        existing.SalespersonId ??= salespersonId;
        AdvanceTo(existing, OpportunityStage.Showed);
        return existing;
    }

    /// <summary>
    /// Moves <paramref name="opportunity"/> (locked by the caller, e.g. through <see cref="FindForVisitAsync"/>) forward to
    /// <paramref name="stage"/> when that is a forward move (<see cref="IsForward"/>), enqueueing <c>crm.opportunity.status_changed</c>;
    /// otherwise leaves it alone (never backwards). Used by showroom visits (Task 14) and appointments (Task 15). True when it moved.
    /// </summary>
    public bool AdvanceTo(Opportunity opportunity, OpportunityStage stage)
    {
        ArgumentNullException.ThrowIfNull(opportunity);
        if (!IsForward(opportunity.Stage, stage))
            return false;
        var from = opportunity.Stage;
        opportunity.Stage = stage;
        EnqueueStageChange(db, opportunity, from, stage);
        return true;
    }

    private static void EnqueueStageChange(PlatformDbContext db, Opportunity opp, OpportunityStage from, OpportunityStage to) =>
        db.Outbox.Enqueue(CrmEvents.OpportunityStatusChanged,
            new OpportunityStatusChangedEvent(opp.Id, opp.CustomerId, opp.RooftopId, from.ToString(), to.ToString(), opp.SalespersonId), opp.RooftopId);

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
        else if (!IsForward(from, to))
        {
            return PipelineResult.Of(PipelineOutcome.InvalidTransition);
        }

        opp.Stage = to;
        if (expectedCloseDate is { } expected)
            opp.ExpectedCloseDate = expected;
        db.Entry(opp).Property(o => o.RowVersion).OriginalValue = rowVersion;
        EnqueueStageChange(db, opp, from, to);
        // Task 13: a Lost opportunity stops its lead's sales process.
        if (to == OpportunityStage.Lost && opp.LeadId is { } leadId)
            await enrollments.StopAsync(db, leadId, EnrollmentService.OpportunityLostReason, autoOnly: false, ct);
        await db.SaveChangesAsync(ct);
        return new PipelineResult(PipelineOutcome.Ok, RowVersion: opp.RowVersion);
    }

    /// <summary>
    /// Assigns the salesperson (active, <c>lead.write</c> at the opportunity's rooftop) and optionally a manager (an active user of the
    /// tenant). A <c>Sold</c> or <c>Lost</c> opportunity is <see cref="PipelineOutcome.InvalidStage"/>: it keeps the owner it closed with,
    /// whom the dashboard credits (Task 17); reopen a lost one first.
    /// </summary>
    public async Task<PipelineResult> AssignAsync(
        Guid opportunityId, byte[] rowVersion, Guid salespersonId, Guid? managerId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        var opp = await db.Set<Opportunity>().SingleOrDefaultAsync(o => o.Id == opportunityId, ct);
        if (opp is null || !allowedRooftops.Contains(opp.RooftopId))
            return PipelineResult.Of(PipelineOutcome.NotFound);
        if (!opp.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return PipelineResult.Of(PipelineOutcome.Stale);
        // Task 17 fix round 1: sales are credited to the owner at close (dashboard), so a closed opportunity is never reassigned.
        if (opp.Stage is OpportunityStage.Sold or OpportunityStage.Lost)
            return PipelineResult.Of(PipelineOutcome.InvalidStage);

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
