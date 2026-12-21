using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using TaskStatus = DealerPlatform.Data.Crm.TaskStatus;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/tasks</c> (Plan 3 Task 10). The rules are on <see cref="TaskService"/>; in short:
/// <list type="bullet">
/// <item><c>GET /api/tasks?assignedTo=me|{userId}&amp;status=&amp;dueBefore=&amp;customerId=&amp;leadId=&amp;page=&amp;pageSize=</c> (<c>lead.read</c>):
/// default <c>me</c>; another user's tasks need <c>lead.assign</c> (403 without it). With <c>customerId</c> or <c>leadId</c> and no
/// <c>assignedTo</c>, every task for that record the caller may see (a salesperson: their own; CRM daily work Task 4). Soonest due first, no
/// due date last. Paging as for leads.
/// <c>GET /api/tasks/{id}</c> (<c>lead.read</c>) gives one task and its <c>ETag</c>.</item>
/// <item><c>POST /api/tasks {title, type, priority, dueAt?, assignedUserId?, customerId?, leadId?, opportunityId?}</c> (<c>lead.write</c>) → 201
/// <c>{id}</c> with <c>ETag</c>. At least one link is required (the table's rule). A lead or opportunity link must be at a rooftop
/// where the caller holds <c>lead.write</c> (404 otherwise); a customer-only task needs the customer to exist. The assignee defaults to
/// the caller; naming someone else needs <c>lead.assign</c> (403) and an eligible target (400).</item>
/// <item><c>POST /api/tasks/{id}/complete {outcome?}</c> and <c>/cancel</c> (<c>lead.write</c>, <c>If-Match</c>): your own task needs only
/// <c>lead.write</c>; someone else's also needs <c>lead.assign</c> at its rooftop (403 when you can see the task but cannot assign,
/// 404 when it is outside your scope). Complete sets <c>Completed</c> and <c>CompletedAt</c> and logs a <c>TaskCompleted</c> activity.
/// Only an Open task changes (409 <c>invalid-transition</c>). 204 with the new <c>ETag</c>.</item>
/// <item><c>POST /api/tasks/{id}/assign {userId}</c> (<c>lead.assign</c>, <c>If-Match</c>): the target must hold <c>lead.write</c> at the
/// related lead's (or opportunity's) rooftop (<c>LeadRouter.IsEligibleAsync</c>); a task with no such rooftop accepts a target eligible at
/// any rooftop where the caller holds <c>lead.assign</c> (400 otherwise).</item>
/// </list>
/// Rows name the customer and the assignee (CRM daily work Task 3): one customer query and one <see cref="ICrmPeopleNames"/> read per answer
/// (<see cref="ItemsAsync"/>, which My day reuses with names it read once for all its rows).
/// Titles and outcomes are customer data and never reach the logs.
/// </summary>
public static class TaskEndpoints
{
    public sealed record TaskItem(
        Guid Id, string Title, string Type, string Priority, string Status, DateTime? DueAt, DateTime? CompletedAt, Guid? AssignedUserId, Guid? CustomerId,
        Guid? LeadId, Guid? OpportunityId, string RowVersion, string? CustomerDisplayName, string? AssignedUserDisplayName);

    public sealed record TaskRequest(
        string? Title, string? Type, string? Priority, DateTime? DueAt, Guid? AssignedUserId, Guid? CustomerId, Guid? LeadId, Guid? OpportunityId);

    public sealed record CompleteRequest(string? Outcome);

    public sealed record TaskAssignRequest(Guid? UserId);

    public static IEndpointRouteBuilder MapTaskEndpoints(this IEndpointRouteBuilder app)
    {
        var tasks = app.MapGroup("/api/tasks");
        // CRM daily work Task 1: documented for the screens.
        const string notOpen = "The task is not Open (problem type invalid-transition).";
        tasks.MapGet("", ListAsync).RequirePermission("lead.read")
            .Documented().WithName("listTasks").WithTags(OpenApiSetup.CrmTag).Produces<LeadEndpoints.PagedResult<TaskItem>>();
        tasks.MapGet("/{id:guid}", GetAsync).RequirePermission("lead.read")
            .Documented().WithName("getTask").WithTags(OpenApiSetup.CrmTag).Produces<TaskItem>().WithETag(StatusCodes.Status200OK);
        tasks.MapPost("", CreateAsync).RequirePermission("lead.write")
            .Documented().WithName("createTask").WithTags(OpenApiSetup.CrmTag).Produces<ActivityEndpoints.CreatedResponse>(StatusCodes.Status201Created)
            .WithETag(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The customer, lead or opportunity was not found, or is outside your rooftops (problem type not-found).");
        tasks.MapPost("/{id:guid}/complete", CompleteAsync).RequirePermission("lead.write")
            .Documented().WithName("completeTask").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent).WithProblem(StatusCodes.Status409Conflict, notOpen);
        tasks.MapPost("/{id:guid}/cancel", CancelAsync).RequirePermission("lead.write")
            .Documented().WithName("cancelTask").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent).WithProblem(StatusCodes.Status409Conflict, notOpen);
        tasks.MapPost("/{id:guid}/assign", AssignAsync).RequirePermission("lead.assign")
            .Documented().WithName("assignTask").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent).WithProblem(StatusCodes.Status409Conflict, notOpen);
        return app;
    }

    internal static TaskActor Actor(PlatformDbContext db, IRooftopScope scope) =>
        new(db.Tenant.UserId ?? Guid.Empty, scope.AllowedRooftops("lead.read"), scope.AllowedRooftops("lead.write"), scope.AllowedRooftops("lead.assign"));

    /// <summary>The people <paramref name="tasks"/> name (their assignees), for one <see cref="ICrmPeopleNames"/> read by the caller.</summary>
    internal static IEnumerable<Guid> PersonIds(IReadOnlyList<CrmTask> tasks) =>
        tasks.Where(t => t.AssignedUserId is not null).Select(t => t.AssignedUserId!.Value).Distinct();

    /// <summary>
    /// The rows of <paramref name="tasks"/> with <paramref name="names"/> already read (they must cover <see cref="PersonIds"/>), so an answer
    /// combining several kinds of rows reads the people directory once. Makes one customer query (none when no task has a customer).
    /// </summary>
    internal static async Task<IReadOnlyList<TaskItem>> ItemsAsync(
        PlatformDbContext db, IReadOnlyDictionary<Guid, string> names, IReadOnlyList<CrmTask> tasks, CancellationToken ct)
    {
        var customers = await CustomerNames.OfAsync(db, [.. tasks.Where(t => t.CustomerId is not null).Select(t => t.CustomerId!.Value)], ct);
        return [.. tasks.Select(t => new TaskItem(t.Id, t.Title, t.Type.ToString(), t.Priority.ToString(), t.Status.ToString(), t.DueAt, t.CompletedAt,
            t.AssignedUserId, t.CustomerId, t.LeadId, t.OpportunityId, Convert.ToBase64String(t.RowVersion),
            t.CustomerId is { } c ? customers.GetValueOrDefault(c) : null, LeadEndpoints.NameOf(names, t.AssignedUserId)))];
    }

    private static async Task<IReadOnlyList<TaskItem>> ItemsAsync(
        PlatformDbContext db, ICrmPeopleNames people, IReadOnlyList<CrmTask> tasks, CancellationToken ct) =>
        await ItemsAsync(db, await people.NamesAsync(db, [.. PersonIds(tasks)], ct), tasks, ct);

    private static async Task<IResult> ListAsync(
        string? assignedTo, string? status, DateTime? dueBefore, Guid? customerId, Guid? leadId, int? page, int? pageSize, TaskService tasks,
        PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = page ?? 1;
        var size = pageSize ?? LeadEndpoints.DefaultPageSize;
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > LeadEndpoints.MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {LeadEndpoints.MaxPageSize}.";
        TaskStatus? statusFilter = null;
        if (status is not null && (statusFilter = PipelineHttp.ParseEnum<TaskStatus>(status)) is null)
            errors["status"] = $"Must be one of {string.Join(", ", Enum.GetNames<TaskStatus>())}.";
        var me = db.Tenant.UserId ?? Guid.Empty;
        // CRM daily work Task 4: a customer or lead filter without assignedTo keeps every task for that record the caller may already see
        // (TaskService.Visible); otherwise the assignee defaults to the caller, as before.
        Guid? assignee = assignedTo is null && (customerId is not null || leadId is not null) ? null : me;
        if (assignedTo is not null && !assignedTo.Equals("me", StringComparison.OrdinalIgnoreCase))
        {
            if (Guid.TryParse(assignedTo, out var parsed))
                assignee = parsed;
            else
                errors["assignedTo"] = "Must be me or a user id.";
        }

        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        if (assignee is { } named && named != me && scope.AllowedRooftops("lead.assign").Count == 0)
            return Forbidden();

        var filter = new TaskListFilter(assignee, statusFilter, dueBefore is { } d ? ActivityEndpoints.Utc(d) : null, customerId, leadId);
        var (items, total) = await tasks.ListAsync(Actor(db, scope), filter, p, size, ct);
        return TypedResults.Ok(new LeadEndpoints.PagedResult<TaskItem>(await ItemsAsync(db, people, items, ct), p, size, total));
    }

    private static async Task<IResult> GetAsync(
        Guid id, HttpResponse response, TaskService tasks, PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var task = await tasks.GetAsync(id, Actor(db, scope), ct);
        if (task is null)
            return PipelineHttp.NotFound("The task was not found.");
        var item = (await ItemsAsync(db, people, [task], ct))[0];
        IfMatch.SetETag(response, task.RowVersion);
        return TypedResults.Ok(item);
    }

    private static async Task<IResult> CreateAsync(TaskRequest body, HttpResponse response, TaskService tasks, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var type = PipelineHttp.ParseEnum<TaskType>(body.Type);
        if (type is null)
            errors["type"] = $"Must be one of {string.Join(", ", Enum.GetNames<TaskType>())}.";
        var priority = PipelineHttp.ParseEnum<TaskPriority>(body.Priority);
        if (priority is null)
            errors["priority"] = $"Must be one of {string.Join(", ", Enum.GetNames<TaskPriority>())}.";
        if (string.IsNullOrWhiteSpace(body.Title) || body.Title.Trim().Length > TaskService.MaxTitleLength)
            errors["title"] = $"Required, at most {TaskService.MaxTitleLength} characters.";
        if (body.CustomerId is null && body.LeadId is null && body.OpportunityId is null)
            errors["customerId"] = "Link the task to a customer, lead or opportunity.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var input = new TaskInput(body.Title, type!.Value, priority!.Value, body.DueAt is { } due ? ActivityEndpoints.Utc(due) : null, body.AssignedUserId,
            body.CustomerId, body.LeadId, body.OpportunityId);
        var result = await tasks.CreateAsync(input, Actor(db, scope), ct);
        if (result.Outcome != PipelineOutcome.Ok)
            return PipelineHttp.Answer(result, response, "The customer, lead or opportunity was not found.");
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.Created($"/api/tasks/{result.Id}", new ActivityEndpoints.CreatedResponse(result.Id!.Value));
    }

    private static async Task<IResult> CompleteAsync(
        Guid id, CompleteRequest? body, HttpRequest request, HttpResponse response, TaskService tasks, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var result = await tasks.CompleteAsync(id, rowVersion, body?.Outcome, Actor(db, scope), ct);
        return PipelineHttp.Answer(result, response, "The task was not found.");
    }

    private static async Task<IResult> CancelAsync(
        Guid id, HttpRequest request, HttpResponse response, TaskService tasks, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var result = await tasks.CancelAsync(id, rowVersion, Actor(db, scope), ct);
        return PipelineHttp.Answer(result, response, "The task was not found.");
    }

    private static async Task<IResult> AssignAsync(
        Guid id, TaskAssignRequest body, HttpRequest request, HttpResponse response, TaskService tasks, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (body.UserId is not { } userId)
            return PipelineHttp.Invalid(new() { ["userId"] = "Required." });
        var result = await tasks.AssignAsync(id, rowVersion, userId, Actor(db, scope), ct);
        return PipelineHttp.Answer(result, response, "The task was not found.");
    }

    private static IResult Forbidden() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.");
}
