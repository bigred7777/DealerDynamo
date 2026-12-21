using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Crm.Pipeline;

/// <summary>The caller of a task operation: who, and the rooftops where they hold each permission the task rules use.</summary>
public sealed record TaskActor(
    Guid UserId, IReadOnlySet<Guid> ReadRooftops, IReadOnlySet<Guid> WriteRooftops, IReadOnlySet<Guid> AssignRooftops);

/// <summary>
/// What a task list keeps (CRM daily work Task 4). Each set member narrows <see cref="TaskService.Visible"/>; <c>Assignee</c> null means anyone
/// whose tasks the caller may see, so no filter widens what the caller sees.
/// </summary>
public sealed record TaskListFilter(Guid? Assignee, TaskStatus? Status, DateTime? DueBefore, Guid? CustomerId, Guid? LeadId);

/// <summary>A new task (already parsed). <c>AssignedUserId</c> null means the caller.</summary>
public sealed record TaskInput(
    string? Title, TaskType Type, TaskPriority Priority, DateTime? DueAt, Guid? AssignedUserId, Guid? CustomerId, Guid? LeadId, Guid? OpportunityId);

/// <summary>
/// Staff to-dos (Plan 3 Task 10). Scoped, on the request's <see cref="PlatformDbContext"/>; callers have checked the route permission
/// and pass the rooftops where the caller holds <c>lead.read</c>, <c>lead.write</c> and <c>lead.assign</c> (<see cref="TaskActor"/>).
/// Writes only <c>crm.*</c>. Never logs titles or outcomes (customer data).
/// <list type="bullet">
/// <item><b>Rooftop.</b> A task linked to a lead or opportunity belongs to that row's rooftop (all its links must be in scope). A task
/// with only a customer link has none: it is visible to its assignee and to anyone holding <c>lead.assign</c> at some rooftop.
/// (The table requires at least one link, so every task has one.)</item>
/// <item><b>Visible</b> (read, 404 otherwise): the assignee sees their own tasks at rooftops where they hold <c>lead.read</c>;
/// <c>lead.assign</c> holders see everyone's at rooftops where they hold <c>lead.assign</c>.</item>
/// <item><b>Complete / cancel</b>: your own task needs <c>lead.write</c> at its rooftop; someone else's needs <c>lead.assign</c> as
/// well. A task at a rooftop outside <c>lead.write</c> scope, or someone else's customer-only task without <c>lead.assign</c>, is
/// <see cref="PipelineOutcome.NotFound"/>; someone else's lead task the caller can write at but not assign at is
/// <see cref="PipelineOutcome.Forbidden"/>. Only an Open task changes (else <see cref="PipelineOutcome.InvalidTransition"/>).
/// Completing logs an Activity of kind <c>TaskCompleted</c> in the same transaction.</item>
/// <item><b>Assign</b> (<c>lead.assign</c>): the target must be <see cref="LeadRouter.IsEligibleAsync"/> at the task's rooftop; a
/// task with no rooftop accepts a target eligible at any rooftop where the CALLER holds <c>lead.assign</c>.</item>
/// </list>
/// Updates carry the caller's <c>If-Match</c> row version into the UPDATE (<see cref="PipelineOutcome.Stale"/> on a mismatch).
/// </summary>
public sealed class TaskService(PlatformDbContext db, TimeProvider time)
{
    public const int MaxTitleLength = 200;
    public const int MaxOutcomeLength = ActivityService.MaxOutcomeLength;

    /// <summary>Open → Completed|Cancelled only.</summary>
    private static bool Changeable(CrmTask t) => t.Status == TaskStatus.Open;

    /// <summary>Tasks <paramref name="actor"/> may read (class remarks). Not tracked.</summary>
    public IQueryable<CrmTask> Visible(TaskActor actor)
    {
        var me = actor.UserId;
        var read = actor.ReadRooftops.ToList();
        var assign = actor.AssignRooftops.ToList();
        var canAssignAnywhere = assign.Count > 0;
        return db.Set<CrmTask>().AsNoTracking().Where(t => !t.IsDeleted
            && (t.LeadId == null && t.OpportunityId == null
                    ? t.AssignedUserId == me || canAssignAnywhere
                    : (t.LeadId == null || db.Set<Lead>().Any(l => l.Id == t.LeadId && !l.IsDeleted
                          && ((t.AssignedUserId == me && read.Contains(l.RooftopId)) || assign.Contains(l.RooftopId))))
                      && (t.OpportunityId == null || db.Set<Opportunity>().Any(o => o.Id == t.OpportunityId && !o.IsDeleted
                          && ((t.AssignedUserId == me && read.Contains(o.RooftopId)) || assign.Contains(o.RooftopId))))));
    }

    public Task<CrmTask?> GetAsync(Guid id, TaskActor actor, CancellationToken ct) =>
        Visible(actor).SingleOrDefaultAsync(t => t.Id == id, ct);

    /// <summary>
    /// One page of the visible tasks <paramref name="filter"/> keeps, soonest due first (no due date last). The caller has checked who may ask
    /// for whom.
    /// </summary>
    public async Task<(IReadOnlyList<CrmTask> Items, int Total)> ListAsync(
        TaskActor actor, TaskListFilter filter, int page, int pageSize, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var query = Visible(actor);
        if (filter.Assignee is { } assignee)
            query = query.Where(t => t.AssignedUserId == assignee);
        if (filter.Status is { } s)
            query = query.Where(t => t.Status == s);
        if (filter.DueBefore is { } before)
            query = query.Where(t => t.DueAt != null && t.DueAt < before);
        if (filter.CustomerId is { } customer)
            query = query.Where(t => t.CustomerId == customer);
        if (filter.LeadId is { } lead)
            query = query.Where(t => t.LeadId == lead);
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(t => t.DueAt == null).ThenBy(t => t.DueAt).ThenBy(t => t.CreatedAt).ThenBy(t => t.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return (items, total);
    }

    public async Task<PipelineResult> CreateAsync(TaskInput input, TaskActor actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        var title = input.Title?.Trim();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(title) || title.Length > MaxTitleLength)
            errors["title"] = $"Required, at most {MaxTitleLength} characters.";
        if (input.CustomerId is null && input.LeadId is null && input.OpportunityId is null)
            errors["customerId"] = "Link the task to a customer, lead or opportunity.";
        if (errors.Count > 0)
            return new PipelineResult(PipelineOutcome.Invalid, errors);

        return await LeadTransaction.RunAsync(db, async token =>
        {
            var customerId = input.CustomerId;
            var rooftops = new List<Guid>();
            if (input.LeadId is { } leadId)
            {
                var lead = await db.Set<Lead>().AsNoTracking().SingleOrDefaultAsync(l => l.Id == leadId && !l.IsDeleted, token);
                if (lead is null || !actor.WriteRooftops.Contains(lead.RooftopId))
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                if (customerId is not null && customerId != lead.CustomerId)
                    return PipelineResult.Invalid("customerId", "The lead belongs to a different customer.");
                customerId = lead.CustomerId;
                rooftops.Add(lead.RooftopId);
            }

            if (input.OpportunityId is { } opportunityId)
            {
                var opportunity = await db.Set<Opportunity>().AsNoTracking().SingleOrDefaultAsync(o => o.Id == opportunityId && !o.IsDeleted, token);
                if (opportunity is null || !actor.WriteRooftops.Contains(opportunity.RooftopId))
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                if (customerId is not null && customerId != opportunity.CustomerId)
                    return PipelineResult.Invalid("opportunityId", "The opportunity belongs to a different customer.");
                if (input.LeadId is { } linkedLead && opportunity.LeadId != linkedLead)
                    return PipelineResult.Invalid("opportunityId", "The opportunity belongs to a different lead.");
                customerId = opportunity.CustomerId;
                rooftops.Add(opportunity.RooftopId);
            }
            else if (input.LeadId is null && !await db.Set<Customer>().AnyAsync(c => c.Id == customerId!.Value && !c.IsDeleted, token))
            {
                return PipelineResult.Of(PipelineOutcome.NotFound);
            }

            var assignee = input.AssignedUserId ?? actor.UserId;
            if (assignee != actor.UserId)
            {
                var check = await CheckAssigneeAsync(assignee, rooftops, actor, "assignedUserId", token);
                if (check is not null)
                    return check;
            }

            var task = new CrmTask
            {
                TenantId = db.Tenant.TenantId ?? Guid.Empty, Title = title!, Type = input.Type, Priority = input.Priority, Status = TaskStatus.Open,
                DueAt = input.DueAt, AssignedUserId = assignee, CustomerId = customerId, LeadId = input.LeadId, OpportunityId = input.OpportunityId,
            };
            db.Add(task);
            await db.SaveChangesAsync(token);
            return new PipelineResult(PipelineOutcome.Ok, RowVersion: task.RowVersion, Id: task.Id);
        }, ct);
    }

    public Task<PipelineResult> CompleteAsync(Guid id, byte[] rowVersion, string? outcome, TaskActor actor, CancellationToken ct)
    {
        var note = outcome?.Trim();
        if (note is { Length: > MaxOutcomeLength })
            return Task.FromResult(PipelineResult.Invalid("outcome", $"At most {MaxOutcomeLength} characters."));
        return ChangeAsync(id, rowVersion, actor, ct, async (task, token) =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            task.Status = TaskStatus.Completed;
            task.CompletedAt = now;
            var customerId = task.CustomerId;
            if (customerId is null && task.LeadId is { } leadId)
                customerId = await db.Set<Lead>().Where(l => l.Id == leadId).Select(l => (Guid?)l.CustomerId).SingleOrDefaultAsync(token);
            if (customerId is null && task.OpportunityId is { } opportunityId)
                customerId = await db.Set<Opportunity>().Where(o => o.Id == opportunityId).Select(o => (Guid?)o.CustomerId).SingleOrDefaultAsync(token);
            db.Add(new Activity
            {
                TenantId = task.TenantId, CustomerId = customerId, LeadId = task.LeadId, OpportunityId = task.OpportunityId, Kind = ActivityKind.TaskCompleted,
                Outcome = string.IsNullOrEmpty(note) ? null : note, Body = $"Task completed: {task.Title}", UserId = db.Tenant.UserId, OccurredAt = now,
            });
        });
    }

    public Task<PipelineResult> CancelAsync(Guid id, byte[] rowVersion, TaskActor actor, CancellationToken ct) =>
        ChangeAsync(id, rowVersion, actor, ct, (task, _) =>
        {
            task.Status = TaskStatus.Cancelled;
            return Task.CompletedTask;
        });

    public async Task<PipelineResult> AssignAsync(Guid id, byte[] rowVersion, Guid userId, TaskActor actor, CancellationToken ct)
    {
        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                var task = await db.Set<CrmTask>().SingleOrDefaultAsync(t => t.Id == id && !t.IsDeleted, token);
                var rooftops = task is null ? null : await RooftopsAsync(task, token);
                // Assigning needs lead.assign at the task's rooftop(s); a task with no rooftop is reachable by any lead.assign holder.
                if (task is null || rooftops is null || !rooftops.All(actor.AssignRooftops.Contains) || (rooftops.Count == 0 && actor.AssignRooftops.Count == 0))
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                if (!task.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return PipelineResult.Of(PipelineOutcome.Stale);
                if (!Changeable(task))
                    return PipelineResult.Of(PipelineOutcome.InvalidTransition);
                var check = await CheckAssigneeAsync(userId, rooftops, actor, "userId", token);
                if (check is not null)
                    return check;

                task.AssignedUserId = userId;
                db.Entry(task).Property(t => t.RowVersion).OriginalValue = rowVersion;
                await db.SaveChangesAsync(token);
                return new PipelineResult(PipelineOutcome.Ok, RowVersion: task.RowVersion);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }

    /// <summary>Shared complete / cancel: scope, ownership, <c>If-Match</c> and the Open check, then <paramref name="apply"/>.</summary>
    private async Task<PipelineResult> ChangeAsync(
        Guid id, byte[] rowVersion, TaskActor actor, CancellationToken ct, Func<CrmTask, CancellationToken, Task> apply)
    {
        try
        {
            return await LeadTransaction.RunAsync(db, async token =>
            {
                var task = await db.Set<CrmTask>().SingleOrDefaultAsync(t => t.Id == id && !t.IsDeleted, token);
                var rooftops = task is null ? null : await RooftopsAsync(task, token);
                if (task is null || rooftops is null)
                    return PipelineResult.Of(PipelineOutcome.NotFound);

                var own = task.AssignedUserId == actor.UserId;
                if (rooftops.Count > 0)
                {
                    if (!rooftops.All(actor.WriteRooftops.Contains))
                        return PipelineResult.Of(PipelineOutcome.NotFound);
                    if (!own && !rooftops.All(actor.AssignRooftops.Contains))
                        return PipelineResult.Of(PipelineOutcome.Forbidden);
                }
                else if (!own && actor.AssignRooftops.Count == 0)
                {
                    return PipelineResult.Of(PipelineOutcome.NotFound);
                }

                if (!task.RowVersion.AsSpan().SequenceEqual(rowVersion))
                    return PipelineResult.Of(PipelineOutcome.Stale);
                if (!Changeable(task))
                    return PipelineResult.Of(PipelineOutcome.InvalidTransition);

                await apply(task, token);
                db.Entry(task).Property(t => t.RowVersion).OriginalValue = rowVersion;
                await db.SaveChangesAsync(token);
                return new PipelineResult(PipelineOutcome.Ok, RowVersion: task.RowVersion);
            }, ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return PipelineResult.Of(PipelineOutcome.Stale);
        }
    }

    /// <summary>The rooftops of the task's lead and opportunity (none when it has neither); null when a linked row is gone.</summary>
    private async Task<List<Guid>?> RooftopsAsync(CrmTask task, CancellationToken ct)
    {
        var rooftops = new List<Guid>();
        if (task.LeadId is { } leadId)
        {
            var rooftop = await db.Set<Lead>().Where(l => l.Id == leadId && !l.IsDeleted).Select(l => (Guid?)l.RooftopId).SingleOrDefaultAsync(ct);
            if (rooftop is null)
                return null;
            rooftops.Add(rooftop.Value);
        }

        if (task.OpportunityId is { } opportunityId)
        {
            var rooftop = await db.Set<Opportunity>().Where(o => o.Id == opportunityId && !o.IsDeleted).Select(o => (Guid?)o.RooftopId).SingleOrDefaultAsync(ct);
            if (rooftop is null)
                return null;
            rooftops.Add(rooftop.Value);
        }

        return rooftops;
    }

    /// <summary>
    /// Null when <paramref name="assignee"/> may take a task at <paramref name="rooftops"/> and the caller may give it:
    /// <see cref="PipelineOutcome.Forbidden"/> without <c>lead.assign</c> there, invalid when the target is not eligible.
    /// </summary>
    private async Task<PipelineResult?> CheckAssigneeAsync(Guid assignee, IReadOnlyList<Guid> rooftops, TaskActor actor, string field, CancellationToken ct)
    {
        const string Message = "The user must be active and hold lead.write at the task's rooftop.";
        if (rooftops.Count > 0)
        {
            if (!rooftops.All(actor.AssignRooftops.Contains))
                return PipelineResult.Of(PipelineOutcome.Forbidden);
            foreach (var rooftop in rooftops)
                if (!await LeadRouter.IsEligibleAsync(db, assignee, rooftop, ct))
                    return PipelineResult.Invalid(field, Message);
            return null;
        }

        if (actor.AssignRooftops.Count == 0)
            return PipelineResult.Of(PipelineOutcome.Forbidden);
        foreach (var rooftop in actor.AssignRooftops)
            if (await LeadRouter.IsEligibleAsync(db, assignee, rooftop, ct))
                return null;
        return PipelineResult.Invalid(field, "The user must be active and hold lead.write at a rooftop you can assign at.");
    }
}
