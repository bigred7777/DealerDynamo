using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/crm/templates</c> (<c>crm.configure</c>): CRUD for <see cref="MessageTemplate"/> (Plan 3 Task 11).
/// <list type="bullet">
/// <item><b>Rules.</b> <c>name</c> 1-200 characters; <c>channel</c> <c>Sms</c> or <c>Email</c> (fixed after create); <c>body</c> required,
/// at most 1600 characters for SMS (100 000 for email); <c>subject</c> email only, at most 200. Body and subject may use only the
/// whitelisted merge fields (<see cref="TemplateRenderer.Fields"/>): an unknown <c>{{field}}</c> is 400 naming it.</item>
/// <item><b>Scope.</b> A rooftop template (<c>rooftopId</c>, fixed after create) is visible and editable only with <c>crm.configure</c> at
/// that rooftop (else 404). A tenant-wide template (<c>rooftopId</c> null) is listed for every <c>crm.configure</c> holder, but creating,
/// changing or deleting one needs <c>crm.configure</c> at every rooftop of the tenant (403 otherwise): it is used at all of them.</item>
/// <item>GET list is paged (<c>page</c>, <c>pageSize</c> ≤ 100; filters <c>channel</c>, <c>rooftopId</c>). PUT and DELETE need
/// <c>If-Match</c> (428/412); DELETE is a soft delete. GET one sets the ETag.</item>
/// </list>
/// </summary>
public static class TemplateEndpoints
{
    private const string Permission = "crm.configure";
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;
    public const int MaxNameLength = 200;

    public sealed record CreateTemplateRequest(string? Name, string? Channel, Guid? RooftopId, string? Subject, string? Body);

    public sealed record UpdateTemplateRequest(string? Name, string? Subject, string? Body);

    public sealed record TemplateView(Guid Id, string Name, string Channel, Guid? RooftopId, string? Subject, string Body, string RowVersion);

    public sealed record CreatedResponse(Guid Id);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    public static IEndpointRouteBuilder MapTemplateEndpoints(this IEndpointRouteBuilder app)
    {
        var templates = app.MapGroup("/api/crm/templates");
        templates.MapGet("", ListAsync).RequirePermission(Permission);
        templates.MapGet("/{id:guid}", GetAsync).RequirePermission(Permission);
        templates.MapPost("", CreateAsync).RequirePermission(Permission);
        templates.MapPut("/{id:guid}", UpdateAsync).RequirePermission(Permission);
        templates.MapDelete("/{id:guid}", DeleteAsync).RequirePermission(Permission);
        return app;
    }

    private static async Task<IResult> ListAsync(
        string? channel, Guid? rooftopId, int? page, int? pageSize, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (p < 1)
            errors["page"] = "Must be 1 or more.";
        if (size is < 1 or > MaxPageSize)
            errors["pageSize"] = $"Must be between 1 and {MaxPageSize}.";
        ContactChannel? only = null;
        if (channel is not null && (only = ParseChannel(channel)) is null)
            errors["channel"] = "Must be Sms or Email.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        var allowed = scope.AllowedRooftops(Permission).ToList();
        if (rooftopId is { } filter && !allowed.Contains(filter))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var query = db.Set<MessageTemplate>().AsNoTracking().Where(t => t.RooftopId == null || allowed.Contains(t.RooftopId.Value));
        if (rooftopId is { } at)
            query = query.Where(t => t.RooftopId == at);
        if (only is { } c)
            query = query.Where(t => t.Channel == c);
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(t => t.Name).ThenBy(t => t.Id).Skip((p - 1) * size).Take(size).ToListAsync(ct);
        return TypedResults.Ok(new PagedResult<TemplateView>([.. items.Select(View)], p, size, total));
    }

    private static async Task<IResult> GetAsync(Guid id, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var template = await db.Set<MessageTemplate>().AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (template is null || !Visible(template, scope))
            return TemplateNotFound();
        IfMatch.SetETag(response, template.RowVersion);
        return TypedResults.Ok(View(template));
    }

    private static async Task<IResult> CreateAsync(CreateTemplateRequest body, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var channel = ParseChannel(body.Channel);
        if (channel is null)
            errors["channel"] = "Must be Sms or Email.";
        else
            Check(channel.Value, body.Name, body.Subject, body.Body, errors);
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        if (body.RooftopId is { } rooftopId)
        {
            if (!scope.AllowedRooftops(Permission).Contains(rooftopId))
                return PipelineHttp.NotFound("The rooftop was not found.");
        }
        else if (!await CoversTenantAsync(db, scope, ct))
        {
            return TenantWideForbidden();
        }

        var template = new MessageTemplate
        {
            TenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("Template writes need a tenant context."),
            Name = body.Name!.Trim(), Channel = channel!.Value, RooftopId = body.RooftopId, Subject = Blank(body.Subject), Body = body.Body!,
        };
        db.Add(template);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/crm/templates/{template.Id}", new CreatedResponse(template.Id));
    }

    private static async Task<IResult> UpdateAsync(
        Guid id, UpdateTemplateRequest body, HttpRequest request, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var template = await db.Set<MessageTemplate>().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (template is null || !Visible(template, scope))
            return TemplateNotFound();
        if (template.RooftopId is null && !await CoversTenantAsync(db, scope, ct))
            return TenantWideForbidden();
        if (!template.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return IfMatch.Stale();

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        Check(template.Channel, body.Name, body.Subject, body.Body, errors);
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);

        template.Name = body.Name!.Trim();
        template.Subject = Blank(body.Subject);
        template.Body = body.Body!;
        db.Entry(template).Property(t => t.RowVersion).OriginalValue = rowVersion;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return IfMatch.Stale();
        }

        IfMatch.SetETag(response, template.RowVersion);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> DeleteAsync(Guid id, HttpRequest request, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var template = await db.Set<MessageTemplate>().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (template is null || !Visible(template, scope))
            return TemplateNotFound();
        if (template.RooftopId is null && !await CoversTenantAsync(db, scope, ct))
            return TenantWideForbidden();
        if (!template.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return IfMatch.Stale();

        db.Entry(template).Property(t => t.RowVersion).OriginalValue = rowVersion;
        db.Remove(template); // soft delete (ISoftDeletable)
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

    /// <summary>The shared field rules of create and update (see the type remarks).</summary>
    private static void Check(ContactChannel channel, string? name, string? subject, string? body, Dictionary<string, string> errors)
    {
        if (string.IsNullOrWhiteSpace(name))
            errors["name"] = "Required.";
        else if (name.Trim().Length > MaxNameLength)
            errors["name"] = $"At most {MaxNameLength} characters.";

        var max = channel == ContactChannel.Sms ? TemplateRenderer.MaxSmsLength : TemplateRenderer.MaxEmailLength;
        if (string.IsNullOrWhiteSpace(body))
            errors["body"] = "Required.";
        else if (body.Length > max)
            errors["body"] = $"At most {max} characters for {channel}.";
        else if (TemplateRenderer.Validate(body) is { Count: > 0 } unknown)
            errors["body"] = "Unknown merge fields: " + string.Join(", ", unknown) + ". Allowed: " + string.Join(", ", TemplateRenderer.Fields) + ".";

        if (channel == ContactChannel.Sms && !string.IsNullOrEmpty(subject))
            errors["subject"] = "An SMS template has no subject.";
        else if (subject?.Length > TemplateRenderer.MaxSubjectLength)
            errors["subject"] = $"At most {TemplateRenderer.MaxSubjectLength} characters.";
        else if (TemplateRenderer.Validate(subject) is { Count: > 0 } unknownSubject)
            errors["subject"] = "Unknown merge fields: " + string.Join(", ", unknownSubject) + ".";
    }

    private static bool Visible(MessageTemplate template, IRooftopScope scope) =>
        template.RooftopId is not { } rooftopId || scope.AllowedRooftops(Permission).Contains(rooftopId);

    /// <summary>Whether the caller holds <c>crm.configure</c> at every rooftop of the tenant (RLS: the tenant's rooftops only).</summary>
    private static async Task<bool> CoversTenantAsync(PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var allowed = scope.AllowedRooftops(Permission);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        return rooftops.All(allowed.Contains);
    }

    private static ContactChannel? ParseChannel(string? value) =>
        PipelineHttp.ParseEnum<ContactChannel>(value) is { } c && c is ContactChannel.Sms or ContactChannel.Email ? c : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static TemplateView View(MessageTemplate t) =>
        new(t.Id, t.Name, t.Channel.ToString(), t.RooftopId, t.Subject, t.Body, Convert.ToBase64String(t.RowVersion));

    private static IResult TemplateNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The template was not found.");

    private static IResult TenantWideForbidden() =>
        Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Tenant-wide templates need crm.configure at every rooftop.");
}
