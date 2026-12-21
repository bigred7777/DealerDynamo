using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Pipeline;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/leads</c> (Plan 3 Task 9). Leads are rooftop-owned: a lead outside the caller's rooftops for the route's permission
/// (<c>lead.read</c> to read, <c>lead.write</c> to change, <c>lead.assign</c> to assign) is 404, as is a <c>rooftopId</c> filter or
/// body rooftop outside that scope. Paging is <c>page</c> / <c>pageSize</c> (default 25, max 100). Changes need <c>If-Match</c>
/// (428 missing, 412 stale) and answer 204 with the new <c>ETag</c>. Request and response bodies never reach the logs (PII).
/// <list type="bullet">
/// <item><c>GET /api/leads?rooftopId=&amp;status=&amp;assignedTo=me|unassigned|{userId}&amp;receivedFrom=&amp;receivedTo=</c> and <c>GET /api/leads/{id}</c> (<c>lead.read</c>). Both carry <c>releasedAt</c> (Plan 6 Task 2): when a lead held while the dealer was suspended was released (its first-response clock starts there); null for a lead never held.</item>
/// <item>Rows name the customer (<see cref="CustomerNames.Display"/>), the lead source and the assigned person (CRM daily work Task 3): one
/// customer query, one source query and one <see cref="ICrmPeopleNames"/> read per answer, never one per row; a person's name is
/// "Name unavailable" while the key that protects names cannot be reached.</item>
/// <item><c>POST /api/leads</c> (<c>lead.write</c>): manual or phone-up entry, processed in the same transaction (<see cref="LeadService.CreateManualAsync"/>) → 201 <c>{leadId, outcome}</c>.</item>
/// <item><c>POST /api/leads/{id}/assign {userId, bdcUserId?}</c> (<c>lead.assign</c>); the target must hold <c>lead.write</c> at the lead's rooftop (400 otherwise). 200 <c>{opportunityMoved}</c> with the new ETag: the lead's open opportunity follows the lead when it was unowned or owned by the previous assignee (<see cref="LeadService.AssignAsync"/>).</item>
/// <item><c>POST /api/leads/{id}/status {status, reason?}</c> (<c>lead.write</c>): 409 <c>invalid-transition</c> for a move not allowed, 400 for a missing reason.</item>
/// <item><c>POST /api/leads/raw/{rawId}/reprocess</c> (<c>crm.configure</c>): see <see cref="RawLeadReprocessor"/>. 202 <c>{rawPayloadId}</c>; 409 when the payload is not <c>Rejected</c>; 422 <c>adf-rejected</c> with the reason when it still is.</item>
/// </list>
/// </summary>
public static class LeadEndpoints
{
    internal const int DefaultPageSize = 25;
    internal const int MaxPageSize = 100;

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    public sealed record LeadListItem(
        Guid Id, Guid RooftopId, Guid CustomerId, Guid LeadSourceId, string Type, string Status, DateTime ReceivedAt, Guid? AssignedUserId,
        Guid? BdcUserId, DateTime? FirstResponseAt, Guid? DuplicateOfLeadId, DateTime? ReleasedAt, string? CustomerDisplayName,
        string LeadSourceName, string? AssignedUserDisplayName);

    public sealed record LeadDetail(
        Guid Id, Guid RooftopId, Guid CustomerId, Guid LeadSourceId, string Type, string Status, DateTime ReceivedAt, Guid? AssignedUserId,
        Guid? BdcUserId, DateTime? FirstResponseAt, Guid? DuplicateOfLeadId, Guid? VehicleOfInterestId, int? DesiredYear, string? DesiredMake,
        string? DesiredModel, string? TradeInDescription, string RowVersion, DateTime? ReleasedAt, string? CustomerDisplayName,
        string LeadSourceName, string? AssignedUserDisplayName);

    public sealed record PersonRequest(string? FirstName, string? LastName, string? Email, string? Phone, string? PostalCode);

    public sealed record VehicleRequest(int? Year, string? Make, string? Model, string? Trim, string? Vin, string? StockNumber, bool? IsNew);

    public sealed record ConsentRequest(string? Channel, string? ContactPoint, string? TextShown, DateTime? CapturedAt);

    /// <summary><c>LeadReceived</c> minus <c>RawPayloadId</c>, <c>Version</c>, <c>ProviderLeadId</c> (set by the server) and <c>FormSubmissionId</c> (the website's).</summary>
    public sealed record ManualLeadRequest(
        Guid? RooftopId, string? SourceName, string? Category, string? Type, PersonRequest? Person, VehicleRequest? Vehicle, string? TradeIn,
        string? Comments, ConsentRequest? Consent, DateTime? ReceivedAt);

    public sealed record ManualLeadResponse(Guid LeadId, string Outcome);

    public sealed record AssignRequest(Guid? UserId, Guid? BdcUserId);

    public sealed record AssignResponse(bool OpportunityMoved);

    public sealed record StatusRequest(string? Status, string? Reason);

    public sealed record ReprocessResponse(Guid RawPayloadId);

    public static IEndpointRouteBuilder MapLeadEndpoints(this IEndpointRouteBuilder app)
    {
        var leads = app.MapGroup("/api/leads");
        // CRM daily work Task 1: the operations the screens use are documented one by one (reprocessing is not).
        leads.MapGet("", ListAsync).RequirePermission("lead.read")
            .Documented().WithName("listLeads").WithTags(OpenApiSetup.CrmTag).Produces<PagedResult<LeadListItem>>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftopId filter names a rooftop outside your lead.read rooftops (problem type not-found).");
        leads.MapGet("/{id:guid}", GetAsync).RequirePermission("lead.read")
            .Documented().WithName("getLead").WithTags(OpenApiSetup.CrmTag).Produces<LeadDetail>().WithETag(StatusCodes.Status200OK);
        leads.MapPost("", CreateAsync).RequirePermission("lead.write")
            .Documented().WithName("createLead").WithTags(OpenApiSetup.CrmTag).Produces<ManualLeadResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your lead.write rooftops (problem type not-found).");
        leads.MapPost("/{id:guid}/assign", AssignAsync).RequirePermission("lead.assign")
            .Documented().WithName("assignLead").WithTags(OpenApiSetup.CrmTag).Produces<AssignResponse>()
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status200OK);
        leads.MapPost("/{id:guid}/status", StatusAsync).RequirePermission("lead.write")
            .Documented().WithName("changeLeadStatus").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The move is not allowed from the lead's current status (problem type invalid-transition).");
        leads.MapPost("/raw/{rawId:guid}/reprocess", ReprocessAsync).RequirePermission("crm.configure");
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, string? status, string? assignedTo, DateTime? receivedFrom, DateTime? receivedTo, int? page, int? pageSize,
        PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {MaxPageSize}.";
        LeadStatus? statusFilter = null;
        if (status is not null && (statusFilter = PipelineHttp.ParseEnum<LeadStatus>(status)) is null)
            errors["status"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadStatus>())}.";
        Guid? assignee = null;
        var unassigned = false;
        if (assignedTo is not null)
        {
            if (assignedTo.Equals("me", StringComparison.OrdinalIgnoreCase))
                assignee = db.Tenant.UserId ?? Guid.Empty;
            else if (assignedTo.Equals("unassigned", StringComparison.OrdinalIgnoreCase))
                unassigned = true; // CRM daily work Task 4: no salesperson (a BDC user alone does not count)
            else if (Guid.TryParse(assignedTo, out var parsed))
                assignee = parsed;
            else
                errors["assignedTo"] = "Must be me, unassigned or a user id.";
        }
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = scope.AllowedRooftops("lead.read").ToList();
        if (rooftopId is { } only && !allowed.Contains(only))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var query = db.Set<Lead>().AsNoTracking().Where(l => allowed.Contains(l.RooftopId));
        if (rooftopId is { } r)
            query = query.Where(l => l.RooftopId == r);
        if (statusFilter is { } s)
            query = query.Where(l => l.Status == s);
        if (assignee is { } a)
            query = query.Where(l => l.AssignedUserId == a);
        if (unassigned)
            query = query.Where(l => l.AssignedUserId == null);
        if (receivedFrom is { } from)
            query = query.Where(l => l.ReceivedAt >= from.ToUniversalTime());
        if (receivedTo is { } to)
            query = query.Where(l => l.ReceivedAt <= to.ToUniversalTime());

        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(l => l.ReceivedAt).ThenBy(l => l.Id).Skip((p - 1) * size).Take(size)
            .Select(l => new { l.Id, l.RooftopId, l.CustomerId, l.LeadSourceId, l.Type, l.Status, l.ReceivedAt, l.AssignedUserId, l.BdcUserId, l.FirstResponseAt, l.DuplicateOfLeadId, l.ReleasedAt })
            .ToListAsync(ct);
        var customers = await CustomerNames.OfAsync(db, [.. items.Select(l => l.CustomerId)], ct);
        var sources = await SourceNamesAsync(db, [.. items.Select(l => l.LeadSourceId)], ct);
        var names = await people.NamesAsync(db, [.. items.Where(l => l.AssignedUserId is not null).Select(l => l.AssignedUserId!.Value)], ct);
        return TypedResults.Ok(new PagedResult<LeadListItem>(
            [.. items.Select(l => new LeadListItem(l.Id, l.RooftopId, l.CustomerId, l.LeadSourceId, l.Type.ToString(), l.Status.ToString(), l.ReceivedAt,
                l.AssignedUserId, l.BdcUserId, l.FirstResponseAt, l.DuplicateOfLeadId, l.ReleasedAt, customers.GetValueOrDefault(l.CustomerId),
                sources.GetValueOrDefault(l.LeadSourceId, ""), NameOf(names, l.AssignedUserId)))], p, size, total));
    }

    private static async Task<IResult> GetAsync(
        Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var l = await db.Set<Lead>().AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (l is null || !scope.AllowedRooftops("lead.read").Contains(l.RooftopId))
            return PipelineHttp.NotFound("The lead was not found.");
        var customers = await CustomerNames.OfAsync(db, [l.CustomerId], ct);
        var sources = await SourceNamesAsync(db, [l.LeadSourceId], ct);
        var names = await people.NamesAsync(db, l.AssignedUserId is { } assignee ? [assignee] : [], ct);
        IfMatch.SetETag(response, l.RowVersion);
        return TypedResults.Ok(new LeadDetail(l.Id, l.RooftopId, l.CustomerId, l.LeadSourceId, l.Type.ToString(), l.Status.ToString(), l.ReceivedAt,
            l.AssignedUserId, l.BdcUserId, l.FirstResponseAt, l.DuplicateOfLeadId, l.VehicleOfInterestId, l.DesiredYear, l.DesiredMake,
            l.DesiredModel, l.TradeInDescription, Convert.ToBase64String(l.RowVersion), l.ReleasedAt, customers.GetValueOrDefault(l.CustomerId),
            sources.GetValueOrDefault(l.LeadSourceId, ""), NameOf(names, l.AssignedUserId)));
    }

    /// <summary>
    /// The names of <paramref name="sourceIds"/> in one query (none for an empty set). A deleted source keeps its name: leads still point at
    /// it (the dashboard reads names the same way). Sources belong to the whole dealership.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<Guid, string>> SourceNamesAsync(
        PlatformDbContext db, IReadOnlyCollection<Guid> sourceIds, CancellationToken ct)
    {
        var ids = sourceIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        return await db.Set<LeadSource>().IgnoreQueryFilters().AsNoTracking().Where(s => ids.Contains(s.Id))
            .Select(s => new { s.Id, s.Name }).ToDictionaryAsync(s => s.Id, s => s.Name, ct);
    }

    /// <summary>The person's name from names read for the whole answer; null when there is no person or the id is not a person of the dealership.</summary>
    internal static string? NameOf(IReadOnlyDictionary<Guid, string> names, Guid? userId) =>
        userId is { } id && names.TryGetValue(id, out var name) ? name : null;

    private static async Task<IResult> CreateAsync(ManualLeadRequest body, LeadService leads, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.RooftopId is null)
            errors["rooftopId"] = "Required.";
        else if (!scope.AllowedRooftops("lead.write").Contains(body.RooftopId.Value))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var source = body.SourceName?.Trim();
        if (string.IsNullOrEmpty(source) || source.Length > 100)
            errors["sourceName"] = "Required, at most 100 characters.";
        var category = PipelineHttp.ParseEnum<LeadSourceCategory>(body.Category);
        if (category is null)
            errors["category"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadSourceCategory>())}.";
        var type = PipelineHttp.ParseEnum<LeadType>(body.Type);
        if (type is null)
            errors["type"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadType>())}.";

        var person = Person(body.Person, errors);
        var consent = Consent(body.Consent, errors);
        if (body.Comments?.Length > 4000)
            errors["comments"] = "At most 4000 characters.";
        if (body.TradeIn?.Length > 500)
            errors["tradeIn"] = "At most 500 characters.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var v = body.Vehicle;
        var lead = new LeadReceived(
            LeadReceived.CurrentVersion, Guid.Empty, body.RooftopId!.Value, source!, category!.Value, type!.Value, null, person!,
            v is null ? null : new DesiredVehicle(v.Year, v.Make, v.Model, v.Trim, v.Vin, v.StockNumber, v.IsNew),
            body.TradeIn, body.Comments, null, consent, body.ReceivedAt is { } at ? at.ToUniversalTime() : null);
        var result = await leads.CreateManualAsync(lead, ct);
        return TypedResults.Created($"/api/leads/{result.LeadId}", new ManualLeadResponse(result.LeadId, result.Outcome.ToString()));
    }

    private static LeadPerson? Person(PersonRequest? p, Dictionary<string, string> errors)
    {
        if (p is null)
        {
            errors["person"] = "Required.";
            return null;
        }

        string? email = null, phone = null;
        if (!string.IsNullOrWhiteSpace(p.Email) && (email = ContactPoints.NormalizeEmail(p.Email)) is null)
            errors["person.email"] = "Not a valid email address.";
        if (!string.IsNullOrWhiteSpace(p.Phone) && (phone = ContactPoints.NormalizePhone(p.Phone)) is null)
            errors["person.phone"] = "Not a valid phone number.";
        if (email is null && phone is null && !errors.ContainsKey("person.email") && !errors.ContainsKey("person.phone"))
            errors["person"] = "An email address or a phone number is required.";
        foreach (var (field, value) in new[] { ("firstName", p.FirstName), ("lastName", p.LastName), ("postalCode", p.PostalCode) })
            if (value?.Length > 100)
                errors[$"person.{field}"] = "At most 100 characters.";
        return new LeadPerson(p.FirstName?.Trim(), p.LastName?.Trim(), email, phone, p.PostalCode?.Trim());
    }

    private static LeadConsent? Consent(ConsentRequest? c, Dictionary<string, string> errors)
    {
        if (c is null)
            return null;
        var channel = PipelineHttp.ParseEnum<ContactChannel>(c.Channel);
        if (channel is null)
            errors["consent.channel"] = "Must be Call, Sms or Email.";
        var point = channel == ContactChannel.Email ? ContactPoints.NormalizeEmail(c.ContactPoint ?? "") : ContactPoints.NormalizePhone(c.ContactPoint ?? "");
        if (channel is not null && point is null)
            errors["consent.contactPoint"] = "Not a valid contact point for the channel.";
        if (string.IsNullOrWhiteSpace(c.TextShown))
            errors["consent.textShown"] = "Required.";
        if (c.CapturedAt is null)
            errors["consent.capturedAt"] = "Required.";
        return channel is { } ch && point is not null && !string.IsNullOrWhiteSpace(c.TextShown) && c.CapturedAt is { } captured
            ? new LeadConsent(ch, point, c.TextShown, captured.ToUniversalTime())
            : null;
    }

    private static async Task<IResult> AssignAsync(
        Guid id, AssignRequest body, HttpRequest request, HttpResponse response, LeadService leads, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (body.UserId is not { } userId)
            return PipelineHttp.Invalid(new() { ["userId"] = "Required." });
        var result = await leads.AssignAsync(id, rowVersion, userId, body.BdcUserId, scope.AllowedRooftops("lead.assign"), ct);
        if (result.Outcome != PipelineOutcome.Ok)
            return PipelineHttp.Answer(result, response, "The lead was not found.");
        IfMatch.SetETag(response, result.RowVersion!);
        return TypedResults.Ok(new AssignResponse(result.OpportunityMoved));
    }

    private static async Task<IResult> StatusAsync(
        Guid id, StatusRequest body, HttpRequest request, HttpResponse response, LeadService leads, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        if (PipelineHttp.ParseEnum<LeadStatus>(body.Status) is not { } to)
            return PipelineHttp.Invalid(new() { ["status"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadStatus>())}." });
        var result = await leads.ChangeStatusAsync(id, rowVersion, to, body.Reason, scope.AllowedRooftops("lead.write"), ct);
        return PipelineHttp.Answer(result, response, "The lead was not found.");
    }

    private static async Task<IResult> ReprocessAsync(
        Guid rawId, RawLeadReprocessor reprocessor, IRooftopScope scope, CancellationToken ct)
    {
        var result = await reprocessor.ReprocessAsync(rawId, scope.AllowedRooftops("crm.configure"), ct);
        return result.Outcome switch
        {
            ReprocessOutcome.Accepted => TypedResults.Accepted((string?)null, new ReprocessResponse(rawId)),
            ReprocessOutcome.NotFound => PipelineHttp.NotFound("The raw lead payload was not found."),
            ReprocessOutcome.NotRejected => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The raw lead payload is not rejected.",
                "Only a Rejected payload can be reprocessed."),
            _ => Problems.Result(StatusCodes.Status422UnprocessableEntity, ProblemTypes.AdfRejected, "The lead could not be read.",
                $"Rejected: {result.Reason}. The payload stays rejected.",
                new Dictionary<string, object?> { ["reason"] = result.Reason, ["rawPayloadId"] = rawId }),
        };
    }
}

/// <summary>Answers shared by the lead and opportunity endpoints.</summary>
internal static class PipelineHttp
{
    public static T? ParseEnum<T>(string? value) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && char.IsLetter(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    public static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    public static IResult NotFound(string title) => Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, title);

    /// <summary>The HTTP answer for a service result: 204 with the new ETag, or the problem for its outcome.</summary>
    public static IResult Answer(PipelineResult result, HttpResponse response, string notFoundTitle)
    {
        switch (result.Outcome)
        {
            case PipelineOutcome.Ok:
                if (result.RowVersion is { } version)
                    IfMatch.SetETag(response, version);
                return TypedResults.NoContent();
            case PipelineOutcome.NotFound:
                return NotFound(notFoundTitle);
            case PipelineOutcome.Stale:
                return IfMatch.Stale();
            case PipelineOutcome.Invalid:
                return Invalid(result.Errors!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal));
            case PipelineOutcome.Forbidden:
                return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "You do not have permission to do this.");
            case PipelineOutcome.InvalidStage:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidStage, "The opportunity is closed.",
                    "A Sold or Lost opportunity keeps the owner it closed with; reopen it first.");
            case PipelineOutcome.SoldViaDealBooking:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.SoldViaDealBooking, "Sold is set by booking a deal.",
                    "An opportunity becomes Sold when its deal is booked; it cannot be set here.");
            default:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.InvalidTransition, "That change is not allowed from the current state.");
        }
    }
}
