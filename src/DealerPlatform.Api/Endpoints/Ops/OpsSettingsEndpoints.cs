using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// <c>/ops/tenants/{tenantId}/settings</c> (actor tier Operator; Plan 4 Task 3, spec 7.5). Same conventions as <see cref="OpsEndpoints"/>:
/// a full operator session (<see cref="AuthSetup.OperatorPolicy"/>), the platform login (dp_platform) on its own connection with the
/// tenant, operator id and IP pinned read-only in SESSION_CONTEXT, and an <c>Ops:SetSetting</c> audit row (operator id, key, rooftop)
/// in the same transaction as the change. An operator sending <c>X-Impersonate-Tenant</c> here is refused (403): changes are made as
/// the operator, never as an impersonated tenant.
/// <list type="bullet">
/// <item><c>GET ?rooftopId=</c>: as <c>GET /api/settings</c>, with <c>editable</c> for the Operator tier. Unknown tenant or rooftop: 404.</item>
/// <item><c>PUT /{key}</c>, body <c>{rooftopId?, value, reason}</c>: through <see cref="SettingsService"/> with tier Operator; the reason
/// is required (400) and lands on the audit rows (<c>ActorTier</c>, <c>Reason</c>). If-Match as for the dealer endpoint (create without,
/// update with). Committed, then the tenant's settings cache is invalidated. 204 with the new ETag.</item>
/// </list>
/// </summary>
public static partial class OpsSettingsEndpoints
{
    public sealed record OpsPutSettingRequest(Guid? RooftopId, string? Value, string? Reason);

    public static IEndpointRouteBuilder MapOpsSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/ops/tenants/{tenantId:guid}/settings").RequireAuthorization(AuthSetup.OperatorPolicy)
            .AddEndpointFilter(async (context, next) =>
                context.HttpContext.Request.Headers.ContainsKey(TenantResolutionMiddleware.ImpersonationHeader)
                    ? Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Settings cannot be changed or read while impersonating.",
                        "Drop the X-Impersonate-Tenant header: operator settings changes are made as the operator.")
                    : await next(context));
        group.MapGet("", ListAsync);
        group.MapPut("/{key}", PutAsync);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, Guid? rooftopId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, SettingsService settings,
        CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return TenantNotFound();
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return SettingsEndpoints.RooftopNotFound();
        var effective = await settings.GetEffectiveAsync(tenantId, rooftopId, EditableBy.Operator, ct);
        return TypedResults.Ok(await SettingsEndpoints.ViewsAsync(db, rooftopId, effective, ct));
    }

    private static async Task<IResult> PutAsync(
        Guid tenantId, string key, OpsPutSettingRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        SettingsService settings, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!SettingsCatalog.All.ContainsKey(key))
            return SettingsEndpoints.UnknownKey();
        if (body.Value is null)
            return SettingsEndpoints.Invalid("value", "Required.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required for an operator change.");
        if (!SettingsEndpoints.TryReadOptionalIfMatch(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        SettingWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            result = await settings.SetAsync(db, tenantId, body.RooftopId, key, body.Value, EditableBy.Operator, body.Reason, new SettingPrecondition(ifMatch), ct);
            if (result is not SettingWriteResult.Ok ok)
                return SettingsEndpoints.Respond(result, context.Response);

            // The Ops: row names the operator (the entity row written by the interceptor has no user: operators are not tenant users).
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
                await db.AuditActionAsync(nameof(TenantSetting), ok.SettingId, AuditSettings.OpsPrefix + "SetSetting",
                    JsonSerializer.Serialize(new { Operator = subject, Key = key, body.RooftopId }, AuditSettings.Json), ct);
            await tx.CommitAsync(ct);
        }

        LogChanged(loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!), subject, key, tenantId);
        await settings.InvalidateAsync(tenantId);
        return SettingsEndpoints.Respond(result, context.Response);
    }

    /// <summary>A context on the operator connection (already open, with its SESSION_CONTEXT), bound to the tenant; it does not own the connection.</summary>
    private static PlatformDbContext Context(SqlConnection connection, Guid tenantId, IRequestInfo request) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connection).Options, new OpsEndpoints.OperatorTenant(tenantId), request);

    private static IResult TenantNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The tenant or record was not found.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} changed setting {Key} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string key, Guid tenantId);
}
