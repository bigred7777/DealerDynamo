using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace DealerPlatform.Api.Endpoints.Settings;

/// <summary>
/// <c>/api/settings</c> (<c>crm.configure</c>; actor tier Dealer): the dealer's view and edit of the settings catalog (Plan 4 Task 3,
/// spec 7.5). Writes go through <see cref="SettingsService"/> only.
/// <list type="bullet">
/// <item><c>GET /api/settings?rooftopId=</c>: every catalog key's effective value at the rooftop (none: the tenant level), its source
/// (<c>default</c>/<c>tenant</c>/<c>rooftop</c>/<c>entitlement-clamped</c>), whether the Dealer tier may edit it at this level
/// (tier and scope), and the
/// <c>rowVersion</c> of the row a PUT with the same <c>rooftopId</c> would update (for a Tenant-scope key, the tenant row; null when
/// that row does not exist yet). A rooftop outside the caller's <c>crm.configure</c> rooftops is 404.</item>
/// <item><c>PUT /api/settings/{key}</c>, body <c>{rooftopId?, value}</c>: creates (no If-Match needed) or updates (If-Match on that
/// row's version: 428 without, 412 when stale) the tenant row (no <c>rooftopId</c>) or the rooftop's row. 204 with the new ETag.
/// Unknown key, scope mismatch, a missing or invalid value: 400. An Operator or System key: 403. A rooftop outside scope: 404. A
/// tenant-level value applies at every rooftop, so writing one needs <c>crm.configure</c> at every rooftop of the tenant (403), as for
/// tenant-wide templates and sales processes.</item>
/// </list>
/// The rooftop is not a route value (see the WARNING on <c>RequirePermission</c>): the handlers check it against <see cref="IRooftopScope"/>.
/// An impersonating operator writes here only with a live impersonation session (Plan 5 Task 6: the PUT is marked
/// <see cref="ImpersonatedWriteMetadata"/>; the session adds <c>crm.configure</c>), with the Dealer tier, audited as the operator
/// (<c>ActorTier</c> Operator, the session's reason, operator id and session id). The bare impersonation header stays read-only, and
/// without a session its support permissions exclude <c>crm.configure</c>.
/// </summary>
public static class SettingsEndpoints
{
    private const string Permission = "crm.configure";

    public sealed record SettingView(
        string Key, string? Value, string Source, bool Editable, string Type, string Scope, string EditableBy, IReadOnlyList<string>? EnumValues,
        string? RowVersion);

    public sealed record PutSettingRequest(Guid? RooftopId, string? Value);

    public static IEndpointRouteBuilder MapSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var settings = app.MapGroup("/api/settings").WithTags("Settings");
        settings.MapGet("", ListAsync).RequirePermission(Permission).WithName("listSettings").Produces<List<SettingView>>();
        // Plan 5 Task 6: the one endpoint an operator may write under an impersonation session (as the dealer's tier; audited as the operator).
        settings.MapPut("/{key}", PutAsync).RequirePermission(Permission).AllowImpersonatedWrite().WithName("putSetting").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Optional).WithETag(StatusCodes.Status204NoContent);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid? rooftopId, RequestTenantContext request, PlatformDbContext db, IRooftopScope scope, SettingsService settings, CancellationToken ct)
    {
        if (rooftopId is { } r && !scope.AllowedRooftops(Permission).Contains(r))
            return RooftopNotFound();
        var tenantId = request.TenantId ?? throw new InvalidOperationException("Settings need a tenant context.");
        var effective = await settings.GetEffectiveAsync(tenantId, rooftopId, EditableBy.Dealer, ct);
        return TypedResults.Ok(await ViewsAsync(db, rooftopId, effective, ct));
    }

    private static async Task<IResult> PutAsync(
        string key, PutSettingRequest body, HttpRequest httpRequest, HttpResponse response, RequestTenantContext request, PlatformDbContext db,
        IRooftopScope scope, SettingsService settings, CancellationToken ct)
    {
        if (!SettingsCatalog.All.ContainsKey(key))
            return UnknownKey();
        if (body.Value is null)
            return Invalid("value", "Required.");
        var allowed = scope.AllowedRooftops(Permission);
        if (body.RooftopId is { } rooftopId && !allowed.Contains(rooftopId))
            return RooftopNotFound();
        if (body.RooftopId is null && !await CoversTenantAsync(db, allowed, ct))
            return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Tenant-wide settings need crm.configure at every rooftop.");
        if (!TryReadOptionalIfMatch(httpRequest, out var ifMatch, out var problem))
            return problem!;

        var tenantId = request.TenantId ?? throw new InvalidOperationException("Settings need a tenant context.");
        // Under an impersonation session the operator acts with the Dealer tier (an Operator or System key is 403, as for a dealer); the
        // audit row names the operator and the session's reason (the audit interceptor attributes every row of the request the same way).
        var auditAs = request.ImpersonationSessionId is not null
            ? new AuditActor(AuditSettings.ImpersonationTier, request.ImpersonationReason)
            : null;
        var result = await settings.SetAsync(db, tenantId, body.RooftopId, key, body.Value, EditableBy.Dealer, null, new SettingPrecondition(ifMatch), ct, auditAs);
        return Respond(result, response);
    }

    /// <summary>The list views for <paramref name="effective"/> with each key's target row version (tenant rows and the rooftop's rows).</summary>
    internal static async Task<List<SettingView>> ViewsAsync(
        PlatformDbContext db, Guid? rooftopId, IReadOnlyList<EffectiveSetting> effective, CancellationToken ct)
    {
        var versions = await db.Set<TenantSetting>().AsNoTracking()
            .Where(s => s.RooftopId == null || s.RooftopId == rooftopId)
            .Select(s => new { s.Key, s.RooftopId, s.RowVersion })
            .ToListAsync(ct);
        return effective.Select(e =>
        {
            var d = SettingsCatalog.All[e.Key];
            var level = d.Scope == SettingScope.Tenant ? null : rooftopId;
            var row = versions.FirstOrDefault(v => v.Key == e.Key && v.RooftopId == level);
            return new SettingView(e.Key, e.Value, e.Source, e.EditableByCaller, d.Type.ToString(), d.Scope.ToString(), d.EditableBy.ToString(),
                d.EnumValues, row is null ? null : Convert.ToBase64String(row.RowVersion));
        }).ToList();
    }

    /// <summary>
    /// If-Match for an upsert: absent is allowed (a create; the service answers 428 if the row exists); present must be one strong
    /// ETag (else 412, as <see cref="IfMatch.TryRead"/>).
    /// </summary>
    internal static bool TryReadOptionalIfMatch(HttpRequest request, out byte[]? rowVersion, out IResult? problem)
    {
        rowVersion = null;
        problem = null;
        var values = request.Headers[HeaderNames.IfMatch];
        if (values.Count == 0 || values.All(string.IsNullOrWhiteSpace))
            return true;
        if (!IfMatch.TryRead(request, out var version, out problem))
            return false;
        rowVersion = version;
        return true;
    }

    /// <summary>The HTTP answer for a <see cref="SettingWriteResult"/>; on success 204 with the row's new ETag.</summary>
    internal static IResult Respond(SettingWriteResult result, HttpResponse response)
    {
        switch (result)
        {
            case SettingWriteResult.Ok ok:
                IfMatch.SetETag(response, ok.RowVersion);
                return TypedResults.NoContent();
            case SettingWriteResult.Cleared:
                return TypedResults.NoContent();
            case SettingWriteResult.NotFound:
                return Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The store has no value of its own for this setting.");
            case SettingWriteResult.UnknownKey:
                return UnknownKey();
            case SettingWriteResult.NotEditable:
                return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "This setting cannot be changed at your level.");
            case SettingWriteResult.WrongScope:
                return Invalid("rooftopId", "This setting is not set at this level: send a rooftopId for a rooftop setting, none for a tenant setting.");
            case SettingWriteResult.Invalid invalid:
                return Invalid("value", invalid.Message);
            case SettingWriteResult.InvalidReason invalidReason:
                return Invalid("reason", invalidReason.Message);
            case SettingWriteResult.ReasonRequired:
                return Invalid("reason", "Required for an operator change.");
            case SettingWriteResult.RooftopNotFound:
                return RooftopNotFound();
            case SettingWriteResult.PreconditionRequired:
                return Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
                    "This update needs an If-Match header.", "Send the rowVersion from your last read of this setting as If-Match.");
            case SettingWriteResult.PreconditionFailed:
                return IfMatch.Stale();
            default:
                throw new InvalidOperationException($"Unhandled settings result {result.GetType().Name}.");
        }
    }

    /// <summary>Whether the caller holds the permission at every rooftop of the tenant (RLS: the tenant's rooftops only).</summary>
    private static async Task<bool> CoversTenantAsync(PlatformDbContext db, IReadOnlySet<Guid> allowed, CancellationToken ct)
    {
        var rooftops = await db.Set<Rooftop>().AsNoTracking().Select(r => r.Id).ToListAsync(ct);
        return rooftops.All(allowed.Contains);
    }

    internal static IResult UnknownKey() => Invalid("key", "Unknown setting.");

    internal static IResult Invalid(string field, string message) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = new Dictionary<string, string> { [field] = message } });

    internal static IResult RooftopNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The rooftop was not found.");
}
