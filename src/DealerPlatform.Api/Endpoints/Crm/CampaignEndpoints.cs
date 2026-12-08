using System.Text.Json;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/campaigns</c> (Plan 3 Task 16), all <c>campaign.manage</c>. Rooftop-owned: a rooftop (or a campaign's rooftop) outside the
/// caller's <c>campaign.manage</c> rooftops is 404. No route value is named <c>rooftopId</c>, so <c>RequirePermission</c> checks "the
/// permission at any rooftop" and every handler checks the exact rooftop with <see cref="IRooftopScope"/>. Rules on <see cref="CampaignService"/>.
/// <list type="bullet">
/// <item><c>POST /api/campaigns {name, type, rooftopId, segmentId? | segmentDefinition?, messageTemplateId?}</c> → 201 <c>{id}</c> with the ETag.</item>
/// <item><c>GET /api/campaigns?rooftopId=&amp;status=&amp;page=&amp;pageSize=</c> (newest first) and <c>GET /api/campaigns/{id}</c> (with
/// the ETag and the recipient counts).</item>
/// <item><c>PATCH /api/campaigns/{id}</c> (same fields, each optional; <c>If-Match</c>) → 204 with the new ETag; Draft or Scheduled only.</item>
/// <item><c>DELETE /api/campaigns/{id}</c> (<c>If-Match</c>) → 204; not while Scheduled or Sending.</item>
/// <item><c>POST /api/campaigns/{id}/preview</c> → <c>{count, sample: [{id, name}]}</c> (first 20 by name).</item>
/// <item><c>POST /api/campaigns/{id}/schedule {scheduledAt}</c> and <c>POST /api/campaigns/{id}/cancel</c> (<c>If-Match</c>) → 204 with the new ETag.</item>
/// </list>
/// Segment definitions that do not compile are 400 <c>validation-failed</c> with the path in <c>errors.segmentDefinition</c>.
/// </summary>
public static class CampaignEndpoints
{
    public sealed record CreateRequest(
        string? Name, string? Type, Guid? RooftopId, Guid? SegmentId, JsonElement? SegmentDefinition, Guid? MessageTemplateId);

    public sealed record PatchRequest(
        string? Name, string? Type, Guid? RooftopId, Guid? SegmentId, JsonElement? SegmentDefinition, Guid? MessageTemplateId);

    public sealed record ScheduleRequest(DateTime? ScheduledAt);

    public sealed record CreateResponse(Guid Id);

    public sealed record CampaignCounts(int Audience, int Sent, int Skipped, int Failed);

    /// <summary>
    /// A campaign. <c>GateBlockedSince</c> (user decision Q1): while a <c>Sending</c> campaign is paused because its sending gate is closed, when
    /// the block began (UTC); null when not paused.
    /// </summary>
    public sealed record CampaignItem(
        Guid Id, Guid RooftopId, string Name, string Type, string Status, Guid? SegmentId, JsonElement? SegmentDefinition, Guid? MessageTemplateId,
        DateTime? ScheduledAt, DateTime CreatedAt, string RowVersion, CampaignCounts? Counts, DateTime? GateBlockedSince = null);

    public sealed record PreviewResponse(int Count, IReadOnlyList<PreviewCustomer> Sample);

    public static IEndpointRouteBuilder MapCampaignEndpoints(this IEndpointRouteBuilder app)
    {
        var campaigns = app.MapGroup("/api/campaigns");
        campaigns.MapPost("", CreateAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapGet("", ListAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapGet("/{id:guid}", GetAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapPatch("/{id:guid}", PatchAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapDelete("/{id:guid}", DeleteAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapPost("/{id:guid}/preview", PreviewAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapPost("/{id:guid}/schedule", ScheduleAsync).RequirePermission(CampaignService.Permission);
        campaigns.MapPost("/{id:guid}/cancel", CancelAsync).RequirePermission(CampaignService.Permission);
        return app;
    }

    private static IReadOnlySet<Guid> Allowed(IRooftopScope scope) => scope.AllowedRooftops(CampaignService.Permission);

    private static async Task<IResult> CreateAsync(
        CreateRequest body, HttpResponse response, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        if (body.RooftopId is not { } rooftopId)
            return PipelineHttp.Invalid(new() { ["rooftopId"] = "Required." });
        if (!Allowed(scope).Contains(rooftopId))
            return PipelineHttp.NotFound("The rooftop was not found.");
        if (PipelineHttp.ParseEnum<CampaignType>(body.Type) is not { } type)
            return PipelineHttp.Invalid(new() { ["type"] = TypeError() });

        var result = await campaigns.CreateAsync(
            new NewCampaign(body.Name, type, rooftopId, body.SegmentId, body.SegmentDefinition, body.MessageTemplateId), Allowed(scope), ct);
        if (result.Outcome != CampaignOutcome.Ok)
            return Problem(result);
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.Created($"/api/campaigns/{result.Id}", new CreateResponse(result.Id!.Value));
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, string? status, int? page, int? pageSize, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = page ?? 1;
        var size = pageSize ?? LeadEndpoints.DefaultPageSize;
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > LeadEndpoints.MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {LeadEndpoints.MaxPageSize}.";
        CampaignStatus? wanted = null;
        if (status is not null && (wanted = PipelineHttp.ParseEnum<CampaignStatus>(status)) is null)
            errors["status"] = $"Must be one of {string.Join(", ", Enum.GetNames<CampaignStatus>())}.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = Allowed(scope).ToList();
        if (rooftopId is { } only && !allowed.Contains(only))
            return PipelineHttp.NotFound("The rooftop was not found.");
        var query = db.Set<Campaign>().AsNoTracking().Where(c => allowed.Contains(c.RooftopId));
        if (rooftopId is { } r)
            query = query.Where(c => c.RooftopId == r);
        if (wanted is { } s)
            query = query.Where(c => c.Status == s);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return TypedResults.Ok(new LeadEndpoints.PagedResult<CampaignItem>([.. rows.Select(c => Item(c, null))], p, size, total));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var campaign = await db.Set<Campaign>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (campaign is null || !Allowed(scope).Contains(campaign.RooftopId))
            return PipelineHttp.NotFound("The campaign was not found.");
        var audience = await db.Set<CampaignAudience>().CountAsync(a => a.CampaignId == id, ct);
        var outcomes = await db.Set<CampaignSend>().Where(s => s.CampaignId == id).GroupBy(s => s.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        IfMatch.SetETag(response, campaign.RowVersion);
        return TypedResults.Ok(Item(campaign, new CampaignCounts(audience, outcomes.GetValueOrDefault(CampaignSendStatus.Sent),
            outcomes.GetValueOrDefault(CampaignSendStatus.Skipped), outcomes.GetValueOrDefault(CampaignSendStatus.Failed))));
    }

    private static async Task<IResult> PatchAsync(
        Guid id, PatchRequest body, HttpRequest request, HttpResponse response, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        CampaignType? type = null;
        if (body.Type is not null && (type = PipelineHttp.ParseEnum<CampaignType>(body.Type)) is null)
            return PipelineHttp.Invalid(new() { ["type"] = TypeError() });
        var result = await campaigns.UpdateAsync(id, rowVersion,
            new CampaignChanges(body.Name, type, body.RooftopId, body.SegmentId, body.SegmentDefinition, body.MessageTemplateId), Allowed(scope), ct);
        return Answer(result, response);
    }

    private static async Task<IResult> DeleteAsync(
        Guid id, HttpRequest request, HttpResponse response, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var result = await campaigns.DeleteAsync(id, rowVersion, Allowed(scope), ct);
        return result.Outcome == CampaignOutcome.Ok ? TypedResults.NoContent() : Problem(result);
    }

    private static async Task<IResult> PreviewAsync(Guid id, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        var (result, preview) = await campaigns.PreviewAsync(id, Allowed(scope), ct);
        return result.Outcome == CampaignOutcome.Ok ? TypedResults.Ok(new PreviewResponse(preview!.Count, preview.Sample)) : Problem(result);
    }

    private static async Task<IResult> ScheduleAsync(
        Guid id, ScheduleRequest? body, HttpRequest request, HttpResponse response, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (body?.ScheduledAt is not { } at)
            return PipelineHttp.Invalid(new() { ["scheduledAt"] = "Required (a past time sends now)." });
        return Answer(await campaigns.ScheduleAsync(id, rowVersion, at, Allowed(scope), ct), response);
    }

    private static async Task<IResult> CancelAsync(
        Guid id, HttpRequest request, HttpResponse response, CampaignService campaigns, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        return Answer(await campaigns.CancelAsync(id, rowVersion, Allowed(scope), ct), response);
    }

    private static string TypeError() => $"Must be one of {string.Join(", ", Enum.GetNames<CampaignType>())}.";

    private static CampaignItem Item(Campaign c, CampaignCounts? counts)
    {
        JsonElement? definition = null;
        if (c.SegmentDefinitionJson is { } json)
        {
            using var document = JsonDocument.Parse(json);
            definition = document.RootElement.Clone();
        }

        return new CampaignItem(c.Id, c.RooftopId, c.Name, c.Type.ToString(), c.Status.ToString(), c.SegmentId, definition, c.MessageTemplateId,
            c.ScheduledAt, c.CreatedAt, Convert.ToBase64String(c.RowVersion), counts, c.GateBlockedSince);
    }

    private static IResult Answer(CampaignResult result, HttpResponse response)
    {
        if (result.Outcome != CampaignOutcome.Ok)
            return Problem(result);
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.NoContent();
    }

    private static IResult Problem(CampaignResult result) => result.Outcome switch
    {
        CampaignOutcome.NotFound => PipelineHttp.NotFound(result.NotFoundTitle ?? "The campaign was not found."),
        CampaignOutcome.Invalid => PipelineHttp.Invalid(result.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal)),
        CampaignOutcome.InvalidStatus => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidStatus,
            "Not allowed in the campaign's current status.",
            "Edit or schedule a Draft or Scheduled campaign; cancel a Scheduled or Sending one; delete one that is not Scheduled or Sending."),
        CampaignOutcome.Stale => IfMatch.Stale(),
        _ => throw new InvalidOperationException($"No answer for {result.Outcome}."),
    };
}
