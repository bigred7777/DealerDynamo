using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/opportunities</c> (Plan 3 Task 9). Rooftop scope, paging and <c>If-Match</c> as for <see cref="LeadEndpoints"/>.
/// <list type="bullet">
/// <item><c>GET /api/opportunities?rooftopId=&amp;stage=&amp;salespersonId=</c> and <c>GET /api/opportunities/{id}</c> (<c>lead.read</c>).</item>
/// <item><c>POST /api/opportunities/{id}/stage {stage, lostReason?, expectedCloseDate?}</c> (<c>lead.write</c>): the rules are on
/// <see cref="OpportunityService"/>. <c>Sold</c> is 409 <c>sold-via-deal-booking</c>; <c>Lost → Contacted</c> needs <c>lead.assign</c>
/// at the opportunity's rooftop (403 otherwise, from <c>IRooftopScope</c>, which reads the same permission set as the route filter).</item>
/// <item><c>POST /api/opportunities/{id}/assign {salespersonId, managerId?}</c> (<c>lead.assign</c>); 409 <c>invalid-stage</c> for a
/// <c>Sold</c> or <c>Lost</c> opportunity, which keeps the owner it closed with (Task 17 fix round 1).</item>
/// </list>
/// </summary>
public static class OpportunityEndpoints
{
    public sealed record OpportunityListItem(
        Guid Id, Guid RooftopId, Guid CustomerId, Guid? LeadId, string Stage, Guid? SalespersonId, Guid? ManagerId, DateOnly? ExpectedCloseDate,
        DateTime? ClosedAt);

    public sealed record OpportunityDetail(
        Guid Id, Guid RooftopId, Guid CustomerId, Guid? LeadId, string Stage, Guid? SalespersonId, Guid? ManagerId, DateOnly? ExpectedCloseDate,
        string? LostReason, Guid? DealId, DateTime? ClosedAt, string RowVersion);

    public sealed record StageRequest(string? Stage, string? LostReason, DateOnly? ExpectedCloseDate);

    public sealed record AssignRequest(Guid? SalespersonId, Guid? ManagerId);

    public static IEndpointRouteBuilder MapOpportunityEndpoints(this IEndpointRouteBuilder app)
    {
        var opportunities = app.MapGroup("/api/opportunities");
        opportunities.MapGet("", ListAsync).RequirePermission("lead.read");
        // CRM daily work Task 1: the operations the screens use are documented one by one (the list and assign are not).
        opportunities.MapGet("/{id:guid}", GetAsync).RequirePermission("lead.read")
            .Documented().WithName("getOpportunity").WithTags(OpenApiSetup.CrmTag).Produces<OpportunityDetail>().WithETag(StatusCodes.Status200OK);
        opportunities.MapPost("/{id:guid}/stage", StageAsync).RequirePermission("lead.write")
            .Documented().WithName("changeOpportunityStage").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The move is not allowed from the opportunity's current stage (problem type invalid-transition), "
                                                        + "or it asks for Sold, which only booking a deal sets (problem type sold-via-deal-booking).");
        opportunities.MapPost("/{id:guid}/assign", AssignAsync).RequirePermission("lead.assign");
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, string? stage, Guid? salespersonId, int? page, int? pageSize, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = page ?? 1;
        var size = pageSize ?? LeadEndpoints.DefaultPageSize;
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > LeadEndpoints.MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {LeadEndpoints.MaxPageSize}.";
        OpportunityStage? stageFilter = null;
        if (stage is not null && (stageFilter = PipelineHttp.ParseEnum<OpportunityStage>(stage)) is null)
            errors["stage"] = $"Must be one of {string.Join(", ", Enum.GetNames<OpportunityStage>())}.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = scope.AllowedRooftops("lead.read").ToList();
        if (rooftopId is { } only && !allowed.Contains(only))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var query = db.Set<Opportunity>().AsNoTracking().Where(o => allowed.Contains(o.RooftopId));
        if (rooftopId is { } r)
            query = query.Where(o => o.RooftopId == r);
        if (stageFilter is { } s)
            query = query.Where(o => o.Stage == s);
        if (salespersonId is { } sp)
            query = query.Where(o => o.SalespersonId == sp);

        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id).Skip((p - 1) * size).Take(size)
            .Select(o => new { o.Id, o.RooftopId, o.CustomerId, o.LeadId, o.Stage, o.SalespersonId, o.ManagerId, o.ExpectedCloseDate, o.ClosedAt })
            .ToListAsync(ct);
        return TypedResults.Ok(new LeadEndpoints.PagedResult<OpportunityListItem>(
            [.. rows.Select(o => new OpportunityListItem(o.Id, o.RooftopId, o.CustomerId, o.LeadId, o.Stage.ToString(), o.SalespersonId, o.ManagerId, o.ExpectedCloseDate, o.ClosedAt))],
            p, size, total));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var o = await db.Set<Opportunity>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (o is null || !scope.AllowedRooftops("lead.read").Contains(o.RooftopId))
            return PipelineHttp.NotFound("The opportunity was not found.");
        IfMatch.SetETag(response, o.RowVersion);
        return TypedResults.Ok(new OpportunityDetail(o.Id, o.RooftopId, o.CustomerId, o.LeadId, o.Stage.ToString(), o.SalespersonId, o.ManagerId,
            o.ExpectedCloseDate, o.LostReason, o.DealId, o.ClosedAt, Convert.ToBase64String(o.RowVersion)));
    }

    private static async Task<IResult> StageAsync(
        Guid id, StageRequest body, HttpRequest request, HttpResponse response, OpportunityService opportunities, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (PipelineHttp.ParseEnum<OpportunityStage>(body.Stage) is not { } to)
            return PipelineHttp.Invalid(new() { ["stage"] = $"Must be one of {string.Join(", ", Enum.GetNames<OpportunityStage>())}." });
        var result = await opportunities.ChangeStageAsync(id, rowVersion, to, body.LostReason, body.ExpectedCloseDate,
            scope.AllowedRooftops("lead.write"), scope.AllowedRooftops("lead.assign"), ct);
        return PipelineHttp.Answer(result, response, "The opportunity was not found.");
    }

    private static async Task<IResult> AssignAsync(
        Guid id, AssignRequest body, HttpRequest request, HttpResponse response, OpportunityService opportunities, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (body.SalespersonId is not { } salespersonId)
            return PipelineHttp.Invalid(new() { ["salespersonId"] = "Required." });
        var result = await opportunities.AssignAsync(id, rowVersion, salespersonId, body.ManagerId, scope.AllowedRooftops("lead.assign"), ct);
        return PipelineHttp.Answer(result, response, "The opportunity was not found.");
    }
}
