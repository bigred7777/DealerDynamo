using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Processes;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Sales processes (Plan 3 Task 13).
/// <list type="bullet">
/// <item><c>/api/crm/sales-processes</c> (<c>crm.configure</c>): CRUD with nested steps (<see cref="SalesProcessService"/> has the
/// rules). A process is tenant-wide (no rooftop: it runs for leads at every rooftop), so any <c>crm.configure</c> holder may read, but
/// create, update and delete need <c>crm.configure</c> at every rooftop of the tenant (403 otherwise), as for tenant-wide templates.
/// GET list is paged (<c>page</c>, <c>pageSize</c> ≤ 100; filter <c>isActive</c>); GET one sets the ETag; PUT (replaces the fields and
/// the step list) and DELETE (soft) need <c>If-Match</c> (428/412).</item>
/// <item><c>POST /api/leads/{id}/enroll {salesProcessId?}</c> (<c>lead.write</c>): 201 <c>{enrollmentId}</c>; 404 for a lead outside the
/// caller's rooftops; 400 for an unknown or inactive process; 409 when the lead already has an active enrollment, is not open, or (no
/// process named) no process matches it.</item>
/// <item><c>POST /api/leads/{id}/enrollment/stop {reason}</c> (<c>lead.write</c>): stops the active enrollment outright (tasks cancelled)
/// with the staff reason (1-200 characters); 204, or 404 when the lead is out of scope or has no Active or Paused enrollment.</item>
/// </list>
/// </summary>
public static class SalesProcessEndpoints
{
    private const string Permission = "crm.configure";
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    public sealed record StepRequest(int? Sequence, string? StepType, int? OffsetMinutes, string? Title, Guid? MessageTemplateId, bool? AutoSend);

    public sealed record ProcessRequest(string? Name, string? Description, string? AppliesToSourceCategory, bool? IsActive, IReadOnlyList<StepRequest>? Steps);

    public sealed record StepView(Guid Id, int Sequence, string StepType, int OffsetMinutes, string? Title, Guid? MessageTemplateId, bool AutoSend);

    public sealed record ProcessView(
        Guid Id, string Name, string? Description, string? AppliesToSourceCategory, bool IsActive, IReadOnlyList<StepView> Steps, string RowVersion);

    public sealed record CreatedResponse(Guid Id);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    public sealed record EnrollRequest(Guid? SalesProcessId);

    public sealed record EnrollResponse(Guid EnrollmentId);

    public sealed record StopRequest(string? Reason);

    public static IEndpointRouteBuilder MapSalesProcessEndpoints(this IEndpointRouteBuilder app)
    {
        var processes = app.MapGroup("/api/crm/sales-processes");
        processes.MapGet("", ListAsync).RequirePermission(Permission);
        processes.MapGet("/{id:guid}", GetAsync).RequirePermission(Permission);
        processes.MapPost("", CreateAsync).RequirePermission(Permission);
        processes.MapPut("/{id:guid}", UpdateAsync).RequirePermission(Permission);
        processes.MapDelete("/{id:guid}", DeleteAsync).RequirePermission(Permission);

        app.MapPost("/api/leads/{id:guid}/enroll", EnrollAsync).RequirePermission("lead.write");
        app.MapPost("/api/leads/{id:guid}/enrollment/stop", StopAsync).RequirePermission("lead.write");
        return app;
    }

    private static async Task<IResult> ListAsync(bool? isActive, int? page, int? pageSize, PlatformDbContext db, CancellationToken ct)
    {
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {MaxPageSize}.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var query = db.Set<SalesProcess>().AsNoTracking();
        if (isActive is { } active)
            query = query.Where(x => x.IsActive == active);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(x => x.Name).ThenBy(x => x.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var steps = (await db.Set<SalesProcessStep>().AsNoTracking().Where(s => ids.Contains(s.SalesProcessId)).ToListAsync(ct))
            .ToLookup(s => s.SalesProcessId);
        return TypedResults.Ok(new PagedResult<ProcessView>([.. rows.Select(r => View(r, steps[r.Id]))], p, size, total));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpResponse response, PlatformDbContext db, CancellationToken ct)
    {
        var process = await db.Set<SalesProcess>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (process is null)
            return ProcessNotFound();
        var steps = await db.Set<SalesProcessStep>().AsNoTracking().Where(s => s.SalesProcessId == id).ToListAsync(ct);
        IfMatch.SetETag(response, process.RowVersion);
        return TypedResults.Ok(View(process, steps));
    }

    private static async Task<IResult> CreateAsync(
        ProcessRequest body, SalesProcessService service, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!await CoversTenantAsync(db, scope, ct))
            return TenantWideForbidden();
        var result = await service.CreateAsync(Input(body), ct);
        if (result.Outcome != PipelineOutcome.Ok)
            return PipelineHttp.Invalid(result.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal));
        return TypedResults.Created($"/api/crm/sales-processes/{result.Id}", new CreatedResponse(result.Id!.Value));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, ProcessRequest body, HttpRequest request, HttpResponse response, SalesProcessService service, PlatformDbContext db,
        IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (!await CoversTenantAsync(db, scope, ct))
            return TenantWideForbidden();
        return PipelineHttp.Answer(await service.UpdateAsync(id, rowVersion, Input(body), ct), response, "The sales process was not found.");
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, HttpRequest request, HttpResponse response, SalesProcessService service, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (!await CoversTenantAsync(db, scope, ct))
            return TenantWideForbidden();
        return PipelineHttp.Answer(await service.DeleteAsync(id, rowVersion, ct), response, "The sales process was not found.");
    }

    private static async Task<IResult> EnrollAsync(
        Guid id, EnrollRequest? body, EnrollmentService enrollments, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!await LeadInScopeAsync(db, scope, id, ct))
            return PipelineHttp.NotFound("The lead was not found.");
        if (body?.SalesProcessId is { } processId && !await db.Set<SalesProcess>().AnyAsync(p => p.Id == processId && p.IsActive, ct))
            return PipelineHttp.Invalid(new() { ["salesProcessId"] = "No such active sales process." });

        var result = await LeadTransaction.RunAsync(db, token => enrollments.EnrollAsync(db, id, body?.SalesProcessId, token), ct);
        return result.Outcome switch
        {
            EnrollOutcome.Enrolled => TypedResults.Created($"/api/leads/{id}", new EnrollResponse(result.EnrollmentId!.Value)),
            EnrollOutcome.LeadNotFound => PipelineHttp.NotFound("The lead was not found."),
            EnrollOutcome.AlreadyEnrolled => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict,
                "The lead already has an active sales process.", null, new Dictionary<string, object?> { ["enrollmentId"] = result.EnrollmentId }),
            EnrollOutcome.NoProcess => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "No active sales process applies to this lead."),
            _ => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidTransition, "Only a New or Working lead can be enrolled."),
        };
    }

    private static async Task<IResult> StopAsync(
        Guid id, StopRequest? body, EnrollmentService enrollments, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var reason = body?.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return PipelineHttp.Invalid(new() { ["reason"] = "Required." });
        if (reason.Length > EnrollmentService.MaxStopReasonLength)
            return PipelineHttp.Invalid(new() { ["reason"] = $"At most {EnrollmentService.MaxStopReasonLength} characters." });
        if (!await LeadInScopeAsync(db, scope, id, ct))
            return PipelineHttp.NotFound("The lead was not found.");

        var stopped = await LeadTransaction.RunAsync(db, token => enrollments.StopAsync(db, id, reason, autoOnly: false, token), ct);
        return stopped > 0 ? TypedResults.NoContent() : PipelineHttp.NotFound("The lead has no active or paused sales process.");
    }

    private static async Task<bool> LeadInScopeAsync(PlatformDbContext db, IRooftopScope scope, Guid leadId, CancellationToken ct)
    {
        var rooftop = await db.Set<Lead>().AsNoTracking().Where(l => l.Id == leadId).Select(l => (Guid?)l.RooftopId).SingleOrDefaultAsync(ct);
        return rooftop is { } r && scope.AllowedRooftops("lead.write").Contains(r);
    }

    /// <summary>Whether the caller holds <c>crm.configure</c> at every rooftop of the tenant (RLS: the tenant's rooftops only).</summary>
    private static async Task<bool> CoversTenantAsync(PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var allowed = scope.AllowedRooftops(Permission);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        return rooftops.All(allowed.Contains);
    }

    private static SalesProcessInput Input(ProcessRequest body) =>
        new(body.Name, body.Description, body.AppliesToSourceCategory, body.IsActive,
            body.Steps?.Select(s => s is null ? null! : new SalesProcessStepInput(s.Sequence, s.StepType, s.OffsetMinutes, s.Title, s.MessageTemplateId, s.AutoSend)).ToList());

    private static ProcessView View(SalesProcess p, IEnumerable<SalesProcessStep> steps) =>
        new(p.Id, p.Name, p.Description, p.AppliesToSourceCategory?.ToString(), p.IsActive,
            [.. steps.OrderBy(s => s.Sequence).Select(s => new StepView(s.Id, s.Sequence, s.StepType.ToString(), s.OffsetMinutes, s.Title, s.MessageTemplateId, s.AutoSend))],
            Convert.ToBase64String(p.RowVersion));

    private static IResult ProcessNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The sales process was not found.");

    private static IResult TenantWideForbidden() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Sales processes need crm.configure at every rooftop.");
}
