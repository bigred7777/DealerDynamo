using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Messaging.Scheduling;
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
/// <item><c>DELETE /{key}?rooftopId=&amp;reason=</c> (staff console Task 12): removes a store's own value through
/// <see cref="SettingsService.ClearAsync"/>, so the store follows the group value (or the default) again. Store level only: no
/// <c>rooftopId</c>, or a key set for the whole group only, is 400 (<c>rooftopId</c>); no reason is 400 (<c>reason</c>). If-Match of the store
/// row required (428 / 412). No store row: 404; unknown tenant or rooftop: 404. The value the store falls back to must pass the key's
/// validator with the store's other values (400 <c>value</c>, for example a quiet-hours window that would end before it starts). Audited
/// as a Delete of the row (its old value in <c>BeforeJson</c>) with tier Operator and the reason, plus an <c>Ops:ClearSetting</c> row
/// naming the operator; the cache is invalidated after the commit. 204, no ETag (there is no row left).</item>
/// </list>
/// <c>/ops/tenants/{tenantId}/entitlements</c> (Plan 4 Task 4): contract entitlements, written only here, as dp_platform (dp_app may only
/// read <c>platform.TenantEntitlement</c>; there is no dealer endpoint). Same session, connection, impersonation refusal and audit
/// conventions as above; every write is audited with tier Operator and the request's reason, plus an <c>Ops:</c> row naming the operator.
/// <list type="bullet">
/// <item><c>GET</c>: every entitlement of the tenant, past, current and future, by key then <c>effectiveFrom</c>, each with its
/// <c>state</c> (past/current/future, by the app clock) and <c>rowVersion</c>. Unknown tenant: 404.</item>
/// <item><c>POST</c>, body <c>{rooftopId?, key, value, effectiveFrom, effectiveTo?, contractRef, reason}</c>: through
/// <see cref="EntitlementService.GrantAsync"/>. 201 with the entitlement and its ETag. Unknown key, a value of the wrong type, a missing
/// or empty period, a missing or too long contract reference (100) or reason (500): 400. Unknown tenant or rooftop: 404. A period that
/// intersects another of the same level and key: 409 <c>entitlement-overlap</c>. Granting <c>sms.allowThirdPartyLeadConsent = true</c>
/// (Plan 4 Task 8) also schedules the tenant's daily kill switch job (<c>crm.consent.third_party_check</c>) at the period's start, or now.</item>
/// <item><c>POST /{entitlementId}/end</c>, body <c>{endAt, reason}</c>: sets <c>effectiveTo</c> (never deletes). If-Match required
/// (428 / 412). <c>endAt</c> before the start or after the current end, or no reason: 400. Unknown entitlement: 404. 204 with the new ETag.</item>
/// <item><c>POST /{entitlementId}/replace</c>, body <c>{value, effectiveFrom, contractRef, reason}</c> (staff console Task 11): through
/// <see cref="EntitlementService.ReplaceAsync"/>, in ONE transaction, ends the period at <c>effectiveFrom</c> and grants the new value for the
/// same key and level from there to the old period's end, so a change to a limit in effect is never half done. If-Match of the replaced period
/// required (428 / 412, checked first). Unknown entitlement or tenant: 404. A period that has already ended (<c>entitlementId</c>), a start
/// not strictly inside the period (<c>effectiveFrom</c>), or the grant's 400s: 400. A key not supported yet: 409 <c>not-supported-yet</c>.
/// 201 with the new period and its ETag, as for a grant; audited as an end (old row) and a grant (new row), the Ops: rows linking the two.</item>
/// <item><c>POST /{entitlementId}/cancel</c>, body <c>{reason}</c> (Task 11 fix round 1): through <see cref="EntitlementService.CancelScheduledAsync"/>,
/// in ONE transaction, ends a period that has not started at its own start and extends the period of the same key and level that ended there
/// (if any) to the cancelled one's end, undoing a replace. If-Match of the scheduled period required (428 / 412, checked first; a concurrent
/// change to the earlier period is 412 too). Unknown: 404. Started or already cancelled (<c>entitlementId</c>), or no reason: 400. 200 with
/// <c>{cancelled, extended}</c> (extended null when nothing ended there) and the cancelled period's ETag; audited as an end and, when one was
/// extended, an update of the earlier period, with <c>Ops:EndEntitlement</c> and <c>Ops:ExtendEntitlement</c> rows linking the two.</item>
/// </list>
/// Entitlements are not cached (they are read from SQL as of now), so nothing is invalidated.
/// </summary>
public static partial class OpsSettingsEndpoints
{
    public sealed record OpsPutSettingRequest(Guid? RooftopId, string? Value, string? Reason);

    public sealed record OpsGrantEntitlementRequest(
        Guid? RooftopId, string? Key, string? Value, DateTime? EffectiveFrom, DateTime? EffectiveTo, string? ContractRef, string? Reason);

    public sealed record OpsEndEntitlementRequest(DateTime? EndAt, string? Reason);

    public sealed record OpsReplaceEntitlementRequest(string? Value, DateTime? EffectiveFrom, string? ContractRef, string? Reason);

    public sealed record OpsCancelEntitlementRequest(string? Reason);

    /// <summary>The answer to a cancel: the cancelled period (now ending at its start) and the earlier period extended over it, if any.</summary>
    public sealed record EntitlementCancelView(EntitlementView Cancelled, EntitlementView? Extended);

    public sealed record EntitlementView(
        Guid Id, Guid? RooftopId, string Key, string Value, DateTime EffectiveFrom, DateTime? EffectiveTo, string ContractRef, string Reason,
        string State, string RowVersion);

    public static IEndpointRouteBuilder MapOpsSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OperatorGroup(app, "/ops/tenants/{tenantId:guid}/settings", "Settings");
        group.MapGet("", ListAsync).WithName("opsListSettings").Produces<List<SettingsEndpoints.SettingView>>();
        group.MapPut("/{key}", PutAsync).WithName("opsPutSetting").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Optional).WithETag(StatusCodes.Status204NoContent);
        group.MapDelete("/{key}", ClearAsync).WithName("opsClearSetting").Produces(StatusCodes.Status204NoContent).WithIfMatch(IfMatchUse.Required);

        var entitlements = OperatorGroup(app, "/ops/tenants/{tenantId:guid}/entitlements", "Entitlements");
        entitlements.MapGet("", ListEntitlementsAsync).WithName("listEntitlements").Produces<List<EntitlementView>>();
        entitlements.MapPost("", GrantEntitlementAsync).WithName("grantEntitlement").Produces<EntitlementView>(StatusCodes.Status201Created)
            .WithETag(StatusCodes.Status201Created);
        entitlements.MapPost("/{entitlementId:guid}/end", EndEntitlementAsync).WithName("endEntitlement").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent);
        entitlements.MapPost("/{entitlementId:guid}/replace", ReplaceEntitlementAsync).WithName("replaceEntitlement")
            .Produces<EntitlementView>(StatusCodes.Status201Created).WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status201Created);
        entitlements.MapPost("/{entitlementId:guid}/cancel", CancelScheduledEntitlementAsync).WithName("cancelScheduledEntitlement")
            .Produces<EntitlementCancelView>(StatusCodes.Status200OK).WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status200OK);
        return app;
    }

    /// <summary>A full operator session; the impersonation header is refused (403): changes are made as the operator.</summary>
    internal static RouteGroupBuilder OperatorGroup(IEndpointRouteBuilder app, string prefix, string what) =>
        app.MapGroup(prefix).RequireAuthorization(AuthSetup.OperatorPolicy).WithTags("Ops").RefusingImpersonation(what);

    /// <summary>
    /// The impersonation header refused (403) on <paramref name="builder"/>'s endpoints, before the handler runs: an operator route acts as the
    /// operator, never as the dealer viewed. Also used alone on the staff re-send (account recovery final fix S11).
    /// </summary>
    internal static TBuilder RefusingImpersonation<TBuilder>(this TBuilder builder, string what) where TBuilder : IEndpointConventionBuilder =>
        builder.AddEndpointFilter(async (context, next) =>
            context.HttpContext.Request.Headers.ContainsKey(TenantResolutionMiddleware.ImpersonationHeader)
                ? Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, $"{what} cannot be changed or read while impersonating.",
                    $"Drop the X-Impersonate-Tenant header: operator {what.ToLowerInvariant()} changes are made as the operator.")
                : await next(context));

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

    private static async Task<IResult> ClearAsync(
        Guid tenantId, string key, Guid? rooftopId, string? reason, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        SettingsService settings, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!SettingsCatalog.All.ContainsKey(key))
            return SettingsEndpoints.UnknownKey();
        if (rooftopId is not { } rooftop || rooftop == Guid.Empty)
            return SettingsEndpoints.Invalid("rooftopId", "Required: only a store's own value can be cleared.");
        if (string.IsNullOrWhiteSpace(reason))
            return SettingsEndpoints.Invalid("reason", "Required for an operator change.");
        if (!SettingsEndpoints.TryReadOptionalIfMatch(context.Request, out var ifMatch, out var problem))
            return problem!;
        if (ifMatch is null)
            return SettingsEndpoints.Respond(new SettingWriteResult.PreconditionRequired(), context.Response);

        var subject = OpsEndpoints.Subject(context);
        SettingWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            result = await settings.ClearAsync(db, tenantId, rooftop, key, EditableBy.Operator, reason, new SettingPrecondition(ifMatch), ct);
            if (result is SettingWriteResult.WrongScope)
                return SettingsEndpoints.Invalid("rooftopId", "This setting is set for the whole group only, so a store has no value of its own to clear.");
            if (result is not SettingWriteResult.Cleared cleared)
                return SettingsEndpoints.Respond(result, context.Response);

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason.Trim())))
                await db.AuditActionAsync(nameof(TenantSetting), cleared.SettingId, AuditSettings.OpsPrefix + "ClearSetting",
                    JsonSerializer.Serialize(new { Operator = subject, Key = key, RooftopId = rooftop }, AuditSettings.Json), ct);
            await tx.CommitAsync(ct);
        }

        LogCleared(loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!), subject, key, tenantId);
        await settings.InvalidateAsync(tenantId);
        return SettingsEndpoints.Respond(result, context.Response);
    }

    private static async Task<IResult> ListEntitlementsAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, EntitlementService entitlements,
        CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return TenantNotFound();
        var now = entitlements.UtcNow;
        return TypedResults.Ok((await entitlements.ListAsync(db, ct)).Select(e => View(e, now)).ToList());
    }

    private static async Task<IResult> GrantEntitlementAsync(
        Guid tenantId, OpsGrantEntitlementRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        EntitlementService entitlements, ILoggerFactory loggers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Key))
            return SettingsEndpoints.Invalid("key", "Required.");
        if (!EntitlementCatalog.All.ContainsKey(body.Key))
            return SettingsEndpoints.Invalid("key", "Unknown entitlement.");
        if (body.Value is null)
            return SettingsEndpoints.Invalid("value", "Required.");
        if (body.EffectiveFrom is not { } from)
            return SettingsEndpoints.Invalid("effectiveFrom", "Required.");
        // Plan 4 Task 12 fix round 1: a key the platform does not act on yet (sms.campaignPerRooftop) cannot be granted away from its default.
        if (EntitlementCatalog.All[body.Key] is { Supported: false } unsupported && !string.Equals(body.Value.Trim(), unsupported.Default, StringComparison.OrdinalIgnoreCase))
            return NotSupportedYet(body.Key);

        var subject = OpsEndpoints.Subject(context);
        EntitlementView view;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            var result = await entitlements.GrantAsync(db, tenantId, body.RooftopId, body.Key, body.Value, from, body.EffectiveTo,
                body.ContractRef ?? "", body.Reason ?? "", ct);
            if (result is not EntitlementWriteResult.Ok ok)
                return Respond(result, context.Response);

            var row = await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == ok.EntitlementId, ct);
            // Plan 4 Task 8: granting the third-party consent override starts its daily kill switch, in the same transaction. Final fix wave
            // (F8): always due now, never at a future period's start: the job is per tenant, so pushing it out would postpone the checks of a
            // period that is already current. The handler reschedules itself while a current or future period exists.
            await AfterGrantAsync(db, tenantId, row, subject, null, entitlements.UtcNow, ct);
            await tx.CommitAsync(ct);
            view = View(row, entitlements.UtcNow);
        }

        LogEntitlementChanged(loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!), subject, "GrantEntitlement", view.Id, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.RowVersion));
        return TypedResults.Created((string?)null, view);
    }

    private static async Task<IResult> EndEntitlementAsync(
        Guid tenantId, Guid entitlementId, OpsEndEntitlementRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, EntitlementService entitlements, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.EndAt is not { } endAt)
            return SettingsEndpoints.Invalid("endAt", "Required.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required to end an entitlement.");
        if (!SettingsEndpoints.TryReadOptionalIfMatch(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        EntitlementWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            result = await entitlements.EndAsync(db, entitlementId, endAt, body.Reason, EditableBy.Operator, new EntitlementPrecondition(ifMatch), ct);
            if (result is not EntitlementWriteResult.Ok)
                return Respond(result, context.Response);

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
                await db.AuditActionAsync(nameof(TenantEntitlement), entitlementId, AuditSettings.OpsPrefix + "EndEntitlement",
                    JsonSerializer.Serialize(new { Operator = subject, EndAt = EntitlementService.ToUtc(endAt) }, AuditSettings.Json), ct);
            await tx.CommitAsync(ct);
        }

        LogEntitlementChanged(loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!), subject, "EndEntitlement", entitlementId, tenantId);
        return Respond(result, context.Response);
    }

    private static async Task<IResult> ReplaceEntitlementAsync(
        Guid tenantId, Guid entitlementId, OpsReplaceEntitlementRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, EntitlementService entitlements, ILoggerFactory loggers, CancellationToken ct)
    {
        // The version is the first thing checked (a stale caller reloads); then the request's required fields.
        if (!SettingsEndpoints.TryReadOptionalIfMatch(context.Request, out var ifMatch, out var problem))
            return problem!;
        if (ifMatch is null)
            return Respond(new EntitlementWriteResult.PreconditionRequired(), context.Response);
        if (body.Value is null)
            return SettingsEndpoints.Invalid("value", "Required.");
        if (body.EffectiveFrom is not { } from)
            return SettingsEndpoints.Invalid("effectiveFrom", "Required.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required to change an entitlement.");

        var subject = OpsEndpoints.Subject(context);
        EntitlementView view;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            // Both halves in this transaction: returning without the commit below rolls back whatever either half saved.
            var result = await entitlements.ReplaceAsync(db, entitlementId, body.Value, from, body.ContractRef ?? "", body.Reason,
                new EntitlementPrecondition(ifMatch), ct);
            if (result is not EntitlementWriteResult.Ok ok)
                return Respond(result, context.Response);

            var row = await db.Set<TenantEntitlement>().AsNoTracking().SingleAsync(e => e.Id == ok.EntitlementId, ct);
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), row.Reason)))
                await db.AuditActionAsync(nameof(TenantEntitlement), entitlementId, AuditSettings.OpsPrefix + "EndEntitlement",
                    JsonSerializer.Serialize(new { Operator = subject, EndAt = row.EffectiveFrom, ReplacedBy = row.Id }, AuditSettings.Json), ct);
            await AfterGrantAsync(db, tenantId, row, subject, entitlementId, entitlements.UtcNow, ct);
            await tx.CommitAsync(ct);
            view = View(row, entitlements.UtcNow);
        }

        var log = loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!);
        LogEntitlementChanged(log, subject, "EndEntitlement", entitlementId, tenantId);
        LogEntitlementChanged(log, subject, "GrantEntitlement", view.Id, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.RowVersion));
        return TypedResults.Created((string?)null, view);
    }

    private static async Task<IResult> CancelScheduledEntitlementAsync(
        Guid tenantId, Guid entitlementId, OpsCancelEntitlementRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, EntitlementService entitlements, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!SettingsEndpoints.TryReadOptionalIfMatch(context.Request, out var ifMatch, out var problem))
            return problem!;
        if (ifMatch is null)
            return Respond(new EntitlementWriteResult.PreconditionRequired(), context.Response);
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required to cancel an entitlement.");

        var subject = OpsEndpoints.Subject(context);
        EntitlementCancelView view;
        Guid? extendedId;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return TenantNotFound();

            // Both halves in this transaction: returning without the commit below rolls back whatever was saved.
            var result = await entitlements.CancelScheduledAsync(db, entitlementId, body.Reason, new EntitlementPrecondition(ifMatch), ct);
            if (result is not EntitlementWriteResult.Cancelled cancelled)
                return Respond(result, context.Response);
            extendedId = cancelled.ExtendedId;

            var rows = await db.Set<TenantEntitlement>().AsNoTracking().Where(e => e.Id == entitlementId || e.Id == extendedId).ToListAsync(ct);
            var cancelledRow = rows.Single(e => e.Id == entitlementId);
            var extendedRow = rows.SingleOrDefault(e => e.Id == extendedId);
            var reason = body.Reason.Trim();
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
            {
                await db.AuditActionAsync(nameof(TenantEntitlement), entitlementId, AuditSettings.OpsPrefix + "EndEntitlement",
                    JsonSerializer.Serialize(new { Operator = subject, EndAt = cancelledRow.EffectiveFrom, Cancelled = true, Extended = extendedId }, AuditSettings.Json), ct);
                if (extendedRow is not null)
                    await db.AuditActionAsync(nameof(TenantEntitlement), extendedRow.Id, AuditSettings.OpsPrefix + "ExtendEntitlement",
                        JsonSerializer.Serialize(new { Operator = subject, extendedRow.EffectiveTo, RestoredOver = entitlementId }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
            var now = entitlements.UtcNow;
            view = new EntitlementCancelView(View(cancelledRow, now), extendedRow is null ? null : View(extendedRow, now));
        }

        var log = loggers.CreateLogger(typeof(OpsSettingsEndpoints).FullName!);
        LogEntitlementChanged(log, subject, "EndEntitlement", entitlementId, tenantId);
        if (extendedId is { } extended)
            LogEntitlementChanged(log, subject, "ExtendEntitlement", extended, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.Cancelled.RowVersion));
        return TypedResults.Ok(view);
    }

    /// <summary>
    /// What follows a saved grant in its transaction (shared by grant and replace): the third-party consent kill switch when that override is
    /// granted (Plan 4 Task 8; final fix wave F8: always due now), and the <c>Ops:GrantEntitlement</c> audit row naming the operator (with the
    /// replaced period's id, <paramref name="replaces"/>, for a replace).
    /// </summary>
    private static async Task AfterGrantAsync(
        PlatformDbContext db, Guid tenantId, TenantEntitlement row, string subject, Guid? replaces, DateTime now, CancellationToken ct)
    {
        if (row.Key == EntitlementKeys.SmsAllowThirdPartyLeadConsent && row.Value == "true")
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.ThirdPartyConsentCheckJob, tenantId, now, ct);

        using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), row.Reason)))
            await db.AuditActionAsync(nameof(TenantEntitlement), row.Id, AuditSettings.OpsPrefix + "GrantEntitlement",
                replaces is { } replaced
                    ? JsonSerializer.Serialize(new { Operator = subject, row.Key, row.RooftopId, row.Value, row.EffectiveFrom, row.EffectiveTo, row.ContractRef, Replaces = replaced },
                        AuditSettings.Json)
                    : JsonSerializer.Serialize(new { Operator = subject, row.Key, row.RooftopId, row.Value, row.EffectiveFrom, row.EffectiveTo, row.ContractRef },
                        AuditSettings.Json), ct);
    }

    /// <summary>409 <c>not-supported-yet</c>: a key the platform does not act on yet, away from its default (Plan 4 Task 12 fix round 1).</summary>
    private static IResult NotSupportedYet(string key) =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ForSlug("not-supported-yet"), "This entitlement is not supported yet.",
            $"'{key}' cannot be granted until the platform supports it.", new Dictionary<string, object?> { ["reasonCode"] = "not-supported-yet" });

    private static EntitlementView View(TenantEntitlement e, DateTime now) =>
        new(e.Id, e.RooftopId, e.Key, e.Value, e.EffectiveFrom, e.EffectiveTo, e.ContractRef, e.Reason,
            now < e.EffectiveFrom ? "future" : e.EffectiveTo is { } to && now >= to ? "past" : "current",
            Convert.ToBase64String(e.RowVersion));

    /// <summary>The HTTP answer for an <see cref="EntitlementWriteResult"/>; on success 204 with the row's new ETag.</summary>
    private static IResult Respond(EntitlementWriteResult result, HttpResponse response)
    {
        switch (result)
        {
            case EntitlementWriteResult.Ok ok:
                IfMatch.SetETag(response, ok.RowVersion);
                return TypedResults.NoContent();
            case EntitlementWriteResult.UnknownKey:
                return SettingsEndpoints.Invalid("key", "Unknown entitlement.");
            case EntitlementWriteResult.Invalid invalid:
                return SettingsEndpoints.Invalid(invalid.Field, invalid.Message);
            case EntitlementWriteResult.Overlap:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.EntitlementOverlap,
                    "The period overlaps another entitlement for this key at this level.",
                    "End the current entitlement first, or start the new one when it ends.");
            case EntitlementWriteResult.RooftopNotFound:
                return SettingsEndpoints.RooftopNotFound();
            case EntitlementWriteResult.NotFound:
                return TenantNotFound();
            case EntitlementWriteResult.NotSupported notSupported:
                return NotSupportedYet(notSupported.Key);
            case EntitlementWriteResult.PreconditionRequired:
                return Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
                    "Changing an entitlement needs an If-Match header.", "Send the rowVersion from your last read of this entitlement as If-Match.");
            case EntitlementWriteResult.PreconditionFailed:
                return IfMatch.Stale();
            default:
                throw new InvalidOperationException($"Unhandled entitlement result {result.GetType().Name}.");
        }
    }

    /// <summary>A context on the operator connection (already open, with its SESSION_CONTEXT), bound to the tenant; it does not own the connection.</summary>
    internal static PlatformDbContext Context(SqlConnection connection, Guid tenantId, IRequestInfo request) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connection).Options, new OpsEndpoints.OperatorTenant(tenantId), request);

    internal static IResult TenantNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The tenant or record was not found.");

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} changed setting {Key} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string key, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} cleared a store value of setting {Key} of tenant {TenantId}")]
    private static partial void LogCleared(ILogger logger, string operatorId, string key, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} did {Action} on entitlement {EntitlementId} of tenant {TenantId}")]
    private static partial void LogEntitlementChanged(ILogger logger, string operatorId, string action, Guid entitlementId, Guid tenantId);
}
