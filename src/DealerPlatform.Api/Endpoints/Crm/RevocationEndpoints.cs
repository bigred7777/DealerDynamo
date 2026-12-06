using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// Possible revocations (Tier 3 flags; user decision U4, ruling R35) and the "customer asked to stop" button (Plan 3 Task 12). A record is
/// scoped to the rooftop of the flagged message's conversation: outside the caller's scope it is 404.
/// <list type="bullet">
/// <item><c>GET /api/crm/possible-revocations?status=Open&amp;page&amp;pageSize</c> (<c>lead.assign</c>): newest first, paged
/// <c>{items, page, pageSize, total}</c>; each item has the ids, status, resolution, the flagged message's text (what staff review) and
/// <c>rowVersion</c> (send it back quoted as <c>If-Match</c>). <c>status</c> is optional (all statuses).</item>
/// <item><c>POST /api/crm/possible-revocations/{id}/confirm</c> (<c>lead.assign</c>, <c>If-Match</c>): an OptOut with <c>Verbal</c> basis,
/// <c>Source staff:{userId}</c>, <c>EvidenceRef revocation:{id}</c>; 204 with the new ETag. 409 <c>invalid-transition</c> when it is no
/// longer Open; 412/428 per If-Match.</item>
/// <item><c>POST /api/crm/possible-revocations/{id}/dismiss {reason}</c> (<c>lead.assign</c>, <c>If-Match</c>): reason required (at most
/// 500 characters); audited (the record is <c>IAudited</c>); 204 with the new ETag.</item>
/// <item><c>POST /api/customers/{id}/opt-out {channel, contactPoint}</c> (<c>lead.write</c>): the customer told staff to stop. An OptOut for
/// one of the customer's own numbers or addresses (<c>Verbal</c>, <c>Source staff:{userId}</c>, <c>EvidenceRef staff-request</c>); any Open
/// flag for the point becomes Confirmed. 201 <c>{id}</c> (the consent row).</item>
/// </list>
/// </summary>
public static class RevocationEndpoints
{
    public sealed record RevocationView(
        Guid Id, string Channel, Guid? CustomerId, Guid MessageId, Guid RooftopId, DateTime DetectedAt, string Status, Guid? ResolvedBy,
        DateTime? ResolvedAt, string? DismissReason, string? Message, string RowVersion);

    public sealed record DismissRequest(string? Reason);

    public sealed record OptOutRequest(string? Channel, string? ContactPoint);

    public sealed record CreatedResponse(Guid Id);

    public static IEndpointRouteBuilder MapRevocationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/crm/possible-revocations");
        group.MapGet("", ListAsync).RequirePermission("lead.assign");
        group.MapPost("/{id:guid}/confirm", ConfirmAsync).RequirePermission("lead.assign");
        group.MapPost("/{id:guid}/dismiss", DismissAsync).RequirePermission("lead.assign");
        app.MapPost("/api/customers/{id:guid}/opt-out", OptOutAsync).RequirePermission("lead.write");
        return app;
    }

    private static async Task<IResult> ListAsync(
        string? status, int? page, int? pageSize, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        PossibleRevocationStatus? wanted = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            wanted = PipelineHttp.ParseEnum<PossibleRevocationStatus>(status);
            if (wanted is null)
                errors["status"] = "Must be Open, Confirmed, Dismissed or AutoConverted.";
        }

        var number = page ?? 1;
        var size = pageSize ?? LeadEndpoints.DefaultPageSize;
        if (number < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > LeadEndpoints.MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {LeadEndpoints.MaxPageSize}.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = scope.AllowedRooftops("lead.assign").ToList();
        var query =
            from r in db.Set<PossibleRevocation>().AsNoTracking()
            join m in db.Set<Message>().IgnoreQueryFilters() on r.MessageId equals m.Id
            join c in db.Set<Conversation>().IgnoreQueryFilters() on m.ConversationId equals c.Id
            where c.RooftopId != null && allowed.Contains(c.RooftopId.Value) && (wanted == null || r.Status == wanted)
            select new { r, m.Body, RooftopId = c.RooftopId!.Value };
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.r.DetectedAt).ThenBy(x => x.r.Id)
            .Skip((number - 1) * size).Take(size).ToListAsync(ct);
        var items = rows.Select(x => new RevocationView(
            x.r.Id, x.r.Channel.ToString(), x.r.CustomerId, x.r.MessageId, x.RooftopId, x.r.DetectedAt, x.r.Status.ToString(), x.r.ResolvedBy,
            x.r.ResolvedAt, x.r.DismissReason, x.Body, Convert.ToBase64String(x.r.RowVersion))).ToList();
        return TypedResults.Ok(new CustomerEndpoints.PagedResult<RevocationView>(items, number, size, total));
    }

    private static async Task<IResult> ConfirmAsync(
        Guid id, HttpRequest request, HttpResponse response, PlatformDbContext db, RevocationService revocations, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var problem))
            return problem!;
        var result = await revocations.ConfirmAsync(db, id, rowVersion, scope.AllowedRooftops("lead.assign"), ct);
        return Answer(result, response);
    }

    private static async Task<IResult> DismissAsync(
        Guid id, DismissRequest body, HttpRequest request, HttpResponse response, PlatformDbContext db, RevocationService revocations,
        IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var problem))
            return problem!;
        var result = await revocations.DismissAsync(db, id, rowVersion, body.Reason, scope.AllowedRooftops("lead.assign"), ct);
        return Answer(result, response);
    }

    private static async Task<IResult> OptOutAsync(Guid id, OptOutRequest body, PlatformDbContext db, RevocationService revocations, CancellationToken ct)
    {
        var result = await revocations.StaffOptOutAsync(db, id, PipelineHttp.ParseEnum<ContactChannel>(body.Channel), body.ContactPoint, ct);
        return result.Outcome switch
        {
            RevocationOutcome.Ok => TypedResults.Created($"/api/customers/{id}/consents/{result.ConsentId}", new CreatedResponse(result.ConsentId!.Value)),
            RevocationOutcome.NotFound => PipelineHttp.NotFound("The customer was not found."),
            RevocationOutcome.Invalid => PipelineHttp.Invalid(new Dictionary<string, string>(result.Errors!, StringComparer.Ordinal)),
            _ => throw new InvalidOperationException("Unexpected opt-out outcome."),
        };
    }

    private static IResult Answer(RevocationResult result, HttpResponse response)
    {
        switch (result.Outcome)
        {
            case RevocationOutcome.Ok:
                IfMatch.SetETag(response, result.RowVersion!);
                return TypedResults.NoContent();
            case RevocationOutcome.NotFound:
                return PipelineHttp.NotFound("The possible revocation was not found.");
            case RevocationOutcome.Stale:
                return IfMatch.Stale();
            case RevocationOutcome.Invalid:
                return PipelineHttp.Invalid(new Dictionary<string, string>(result.Errors!, StringComparer.Ordinal));
            default:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidTransition, "The possible revocation is no longer open.");
        }
    }
}
