using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/crm/routing-rules</c> (<c>crm.configure</c>): CRUD for <see cref="LeadRoutingRule"/>. Rules are rooftop-owned: a rule (or a
/// <c>rooftopId</c> filter or create) at a rooftop outside the user's <c>crm.configure</c> rooftops is 404. A rule's team and BDC
/// team must exist in the tenant and be tenant-wide or at the rule's rooftop (400 otherwise); <c>alsoAssignBdc</c> needs a
/// <c>bdcTeamId</c>; a match lead source must exist. PUT replaces the editable fields (the rooftop is fixed); PUT and DELETE need
/// <c>If-Match</c> (428/412). DELETE is a soft delete. Two live rules at one rooftop may not share a priority (409). The router's
/// round-robin cursors are shown read-only (<c>lastAssignedUserId</c>, <c>lastBdcUserId</c>), joined from <c>crm.LeadRoutingCursor</c>
/// (ruling R22): they live off the rule row, so routing leads never changes the rule's ETag.
/// </summary>
public static class RoutingRuleEndpoints
{
    private const string Permission = "crm.configure";
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    public sealed record CreateRuleRequest(
        Guid? RooftopId, int? Priority, string? MatchCategory, string? MatchLeadType, Guid? MatchLeadSourceId, Guid? TeamId,
        bool? AlsoAssignBdc, Guid? BdcTeamId, bool? IsActive);

    public sealed record UpdateRuleRequest(
        int? Priority, string? MatchCategory, string? MatchLeadType, Guid? MatchLeadSourceId, Guid? TeamId, bool? AlsoAssignBdc,
        Guid? BdcTeamId, bool? IsActive);

    public sealed record RuleView(
        Guid Id, Guid RooftopId, int Priority, string? MatchCategory, string? MatchLeadType, Guid? MatchLeadSourceId, Guid TeamId,
        bool AlsoAssignBdc, Guid? BdcTeamId, Guid? LastAssignedUserId, Guid? LastBdcUserId, bool IsActive, string RowVersion);

    public sealed record CreatedResponse(Guid Id);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    private sealed record Fields(
        int Priority, LeadSourceCategory? MatchCategory, LeadType? MatchLeadType, Guid? MatchLeadSourceId, Guid TeamId, bool AlsoAssignBdc,
        Guid? BdcTeamId, bool IsActive);

    public static IEndpointRouteBuilder MapRoutingRuleEndpoints(this IEndpointRouteBuilder app)
    {
        var rules = app.MapGroup("/api/crm/routing-rules");
        rules.MapGet("", ListAsync).RequirePermission(Permission);
        rules.MapGet("/{id:guid}", GetAsync).RequirePermission(Permission);
        rules.MapPost("", CreateAsync).RequirePermission(Permission);
        rules.MapPut("/{id:guid}", UpdateAsync).RequirePermission(Permission);
        rules.MapDelete("/{id:guid}", DeleteAsync).RequirePermission(Permission);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, int? page, int? pageSize, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        if (p < 1)
            return Invalid(new() { ["page"] = "Must be 1 or more." });
        if (size is < 1 or > MaxPageSize)
            return Invalid(new() { ["pageSize"] = $"Must be between 1 and {MaxPageSize}." });

        var allowed = scope.AllowedRooftops(Permission).ToList();
        if (rooftopId is { } filter && !allowed.Contains(filter))
            return RooftopNotFound();

        var query = db.Set<LeadRoutingRule>().AsNoTracking().Where(r => allowed.Contains(r.RooftopId));
        if (rooftopId is { } only)
            query = query.Where(r => r.RooftopId == only);
        var total = await query.CountAsync(ct);
        var items = await WithCursors(db, query.OrderBy(r => r.RooftopId).ThenBy(r => r.Priority).ThenBy(r => r.Id)
            .Skip((p - 1) * size).Take(size)).ToListAsync(ct);
        return TypedResults.Ok(new PagedResult<RuleView>([.. items.Select(View)], p, size, total));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var row = await WithCursors(db, db.Set<LeadRoutingRule>().AsNoTracking().Where(r => r.Id == id)).SingleOrDefaultAsync(ct);
        if (row is null || !scope.AllowedRooftops(Permission).Contains(row.Rule.RooftopId))
            return RuleNotFound();
        IfMatch.SetETag(response, row.Rule.RowVersion);
        return TypedResults.Ok(View(row));
    }

    private static async Task<IResult> CreateAsync(CreateRuleRequest body, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.RooftopId is { } rooftopId && !scope.AllowedRooftops(Permission).Contains(rooftopId))
            return RooftopNotFound();
        if (body.RooftopId is null)
            errors["rooftopId"] = "Required.";

        var fields = ParseFields(body.Priority, body.MatchCategory, body.MatchLeadType, body.MatchLeadSourceId, body.TeamId, body.AlsoAssignBdc, body.BdcTeamId, body.IsActive, errors);
        if (body.RooftopId is { } at)
            await CheckReferencesAsync(db, at, body.MatchLeadSourceId, body.TeamId, body.BdcTeamId, errors, ct);
        if (fields is null || errors.Count > 0)
            return Invalid(errors);

        var rule = new LeadRoutingRule
        {
            TenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Routing rule writes need a tenant context."),
            RooftopId = body.RooftopId!.Value,
        };
        Apply(rule, fields);
        db.Add(rule);
        if (!await SaveOrConflictAsync(db, ct))
            return PriorityTaken();
        return TypedResults.Created($"/api/crm/routing-rules/{rule.Id}", new CreatedResponse(rule.Id));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, UpdateRuleRequest body, HttpRequest request, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var rule = await db.Set<LeadRoutingRule>().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null || !scope.AllowedRooftops(Permission).Contains(rule.RooftopId))
            return RuleNotFound();
        if (!rule.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return IfMatch.Stale();

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var fields = ParseFields(body.Priority, body.MatchCategory, body.MatchLeadType, body.MatchLeadSourceId, body.TeamId, body.AlsoAssignBdc, body.BdcTeamId, body.IsActive, errors);
        await CheckReferencesAsync(db, rule.RooftopId, body.MatchLeadSourceId, body.TeamId, body.BdcTeamId, errors, ct);
        if (fields is null || errors.Count > 0)
            return Invalid(errors);

        Apply(rule, fields);
        // The database re-checks the version: a write (or a routed lead) between our read and this save fails here.
        db.Entry(rule).Property(r => r.RowVersion).OriginalValue = rowVersion;
        try
        {
            if (!await SaveOrConflictAsync(db, ct))
                return PriorityTaken();
        }
        catch (DbUpdateConcurrencyException)
        {
            return IfMatch.Stale();
        }

        IfMatch.SetETag(response, rule.RowVersion);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpRequest request, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var rule = await db.Set<LeadRoutingRule>().SingleOrDefaultAsync(r => r.Id == id, ct);
        if (rule is null || !scope.AllowedRooftops(Permission).Contains(rule.RooftopId))
            return RuleNotFound();
        if (!rule.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return IfMatch.Stale();

        db.Entry(rule).Property(r => r.RowVersion).OriginalValue = rowVersion;
        db.Remove(rule); // soft delete (ISoftDeletable)
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return IfMatch.Stale();
        }

        return TypedResults.NoContent();
    }

    /// <summary>Shape checks; null (with <paramref name="errors"/> filled) when a required field is missing or malformed.</summary>
    private static Fields? ParseFields(
        int? priority, string? matchCategory, string? matchLeadType, Guid? matchLeadSourceId, Guid? teamId, bool? alsoAssignBdc,
        Guid? bdcTeamId, bool? isActive, Dictionary<string, string> errors)
    {
        if (priority is null)
            errors["priority"] = "Required.";
        else if (priority < 0)
            errors["priority"] = "Must be 0 or more.";

        LeadSourceCategory? category = null;
        if (matchCategory is not null && (category = ParseEnum<LeadSourceCategory>(matchCategory)) is null)
            errors["matchCategory"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadSourceCategory>())}, or null.";
        LeadType? leadType = null;
        if (matchLeadType is not null && (leadType = ParseEnum<LeadType>(matchLeadType)) is null)
            errors["matchLeadType"] = $"Must be one of {string.Join(", ", Enum.GetNames<LeadType>())}, or null.";

        if (teamId is null)
            errors["teamId"] = "Required.";
        var bdc = alsoAssignBdc ?? false;
        if (bdc && bdcTeamId is null)
            errors["bdcTeamId"] = "Required when alsoAssignBdc is true.";

        if (priority is not { } p || p < 0 || teamId is not { } team || errors.Count > 0)
            return null;
        return new Fields(p, category, leadType, matchLeadSourceId, team, bdc, bdcTeamId, isActive ?? true);
    }

    /// <summary>
    /// The lead source and teams must exist in the tenant (RLS hides other tenants' rows, so theirs read as missing), and a team
    /// bound to a rooftop must be bound to the rule's rooftop. The composite FKs back the tenant half in the database.
    /// </summary>
    private static async Task CheckReferencesAsync(
        PlatformDbContext db, Guid rooftopId, Guid? matchLeadSourceId, Guid? teamId, Guid? bdcTeamId, Dictionary<string, string> errors, CancellationToken ct)
    {
        if (matchLeadSourceId is { } sourceId && !await db.Set<LeadSource>().AnyAsync(s => s.Id == sourceId, ct))
            errors["matchLeadSourceId"] = "No such lead source.";

        var teamIds = new[] { teamId, bdcTeamId }.OfType<Guid>().ToList();
        if (teamIds.Count == 0)
            return;
        var teams = await db.Set<Team>().AsNoTracking().Where(t => teamIds.Contains(t.Id))
            .Select(t => new { t.Id, t.RooftopId }).ToDictionaryAsync(t => t.Id, t => t.RooftopId, ct);

        void Check(Guid id, string field)
        {
            if (!teams.TryGetValue(id, out var teamRooftop))
                errors.TryAdd(field, "No such team.");
            else if (teamRooftop is { } r && r != rooftopId)
                errors.TryAdd(field, "The team belongs to another rooftop; use a tenant-wide team or one at the rule's rooftop.");
        }

        if (teamId is { } team)
            Check(team, "teamId");
        if (bdcTeamId is { } bdcTeam)
            Check(bdcTeam, "bdcTeamId");
    }

    private static void Apply(LeadRoutingRule rule, Fields fields)
    {
        rule.Priority = fields.Priority;
        rule.MatchCategory = fields.MatchCategory;
        rule.MatchLeadType = fields.MatchLeadType;
        rule.MatchLeadSourceId = fields.MatchLeadSourceId;
        rule.TeamId = fields.TeamId;
        rule.AlsoAssignBdc = fields.AlsoAssignBdc;
        rule.BdcTeamId = fields.BdcTeamId;
        rule.IsActive = fields.IsActive;
    }

    private sealed record RuleWithCursors(LeadRoutingRule Rule, Guid? LastAssignedUserId, Guid? LastBdcUserId);

    private static IQueryable<RuleWithCursors> WithCursors(PlatformDbContext db, IQueryable<LeadRoutingRule> rules)
    {
        var cursors = db.Set<LeadRoutingCursor>();
        return rules.Select(r => new RuleWithCursors(
            r,
            cursors.Where(c => c.RuleId == r.Id && c.Kind == RoutingCursorKind.Sales).Select(c => (Guid?)c.LastUserId).FirstOrDefault(),
            cursors.Where(c => c.RuleId == r.Id && c.Kind == RoutingCursorKind.Bdc).Select(c => (Guid?)c.LastUserId).FirstOrDefault()));
    }

    private static RuleView View(RuleWithCursors row)
    {
        var r = row.Rule;
        return new(
            r.Id, r.RooftopId, r.Priority, r.MatchCategory?.ToString(), r.MatchLeadType?.ToString(), r.MatchLeadSourceId, r.TeamId,
            r.AlsoAssignBdc, r.BdcTeamId, row.LastAssignedUserId, row.LastBdcUserId, r.IsActive, Convert.ToBase64String(r.RowVersion));
    }

    private static async Task<bool> SaveOrConflictAsync(PlatformDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private static T? ParseEnum<T>(string? value) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && char.IsLetter(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    private static IResult PriorityTaken() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "Another rule at this rooftop already has this priority.");

    private static IResult RuleNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The routing rule was not found.");

    private static IResult RooftopNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The rooftop was not found.");
}
