using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// <c>/ops/tenants/{tenantId}/third-party-consent-sources</c>: the allowlist of lead sources whose consent the third-party override accepts
/// (Plan 4 Task 8, spec 7.9 safeguard 1). Same conventions as <see cref="OpsSettingsEndpoints"/>: a full operator session, the platform login
/// (dp_platform: the only login that may write the list) on its own connection with the tenant pinned in SESSION_CONTEXT, impersonation refused
/// (403), every write audited with tier Operator in the same transaction (the IAudited row, plus an <c>Ops:</c> row naming the operator).
/// <list type="bullet">
/// <item><c>GET</c>: the allowlisted sources (<c>leadSourceId</c>, the source's name, who approved it, when, why, <c>rowVersion</c>). Unknown
/// tenant: 404.</item>
/// <item><c>POST</c>, body <c>{leadSourceId, reason}</c>: adds the source. The reason is required (the contract reference and indemnity
/// acknowledgement). 201 with the row and its ETag; 400 for a missing field or a lead source the tenant does not have; 409 when it is already
/// listed.</item>
/// <item><c>DELETE /{leadSourceId}?reason=</c>: removes the source. The reason is required (400), as for POST; If-Match required (428 / 412).
/// Future sends on that source's consent are denied; past consent rows are not changed (ruling R12). 204; 404 naming the lead source when it
/// is not listed.</item>
/// </list>
/// </summary>
public static partial class OpsThirdPartyConsentEndpoints
{
    public sealed record OpsAddThirdPartyConsentSourceRequest(Guid? LeadSourceId, string? Reason);

    public sealed record ThirdPartyConsentSourceView(
        Guid Id, Guid LeadSourceId, string LeadSourceName, DateTime ApprovedAt, string ApprovedBy, string Reason, string RowVersion);

    public static IEndpointRouteBuilder MapOpsThirdPartyConsentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/third-party-consent-sources", "Third-party consent sources");
        group.MapGet("", ListAsync).WithName("listThirdPartyConsentSources").Produces<List<ThirdPartyConsentSourceView>>();
        group.MapPost("", AddAsync).WithName("addThirdPartyConsentSource").Produces<ThirdPartyConsentSourceView>(StatusCodes.Status201Created)
            .WithETag(StatusCodes.Status201Created);
        group.MapDelete("/{leadSourceId:guid}", RemoveAsync).WithName("removeThirdPartyConsentSource").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();
        return TypedResults.Ok(await ViewsAsync(db, null, ct));
    }

    private static async Task<IResult> AddAsync(
        Guid tenantId, OpsAddThirdPartyConsentSourceRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        TimeProvider time, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.LeadSourceId is not { } leadSourceId || leadSourceId == Guid.Empty)
            return SettingsEndpoints.Invalid("leadSourceId", "Required.");
        var reason = body.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return SettingsEndpoints.Invalid("reason", "Required: the contract reference and indemnity acknowledgement.");
        if (reason.Length > ThirdPartyConsentSource.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {ThirdPartyConsentSource.MaxReasonLength} characters.");

        var subject = OpsEndpoints.Subject(context);
        ThirdPartyConsentSourceView view;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();
            if (!await db.Set<LeadSource>().AnyAsync(s => s.Id == leadSourceId, ct))
                return SettingsEndpoints.Invalid("leadSourceId", "The tenant has no such lead source.");
            if (await db.Set<ThirdPartyConsentSource>().AnyAsync(s => s.LeadSourceId == leadSourceId, ct))
                return AlreadyListed();

            var row = new ThirdPartyConsentSource
            {
                TenantId = tenantId, LeadSourceId = leadSourceId, ApprovedAt = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime),
                ApprovedBy = subject.Length > ThirdPartyConsentSource.MaxApprovedByLength ? subject[..ThirdPartyConsentSource.MaxApprovedByLength] : subject,
                Reason = reason,
            };
            db.Add(row);
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
                {
                    return AlreadyListed();
                }

                await db.AuditActionAsync(nameof(ThirdPartyConsentSource), row.Id, AuditSettings.OpsPrefix + "AllowThirdPartySource",
                    JsonSerializer.Serialize(new { Operator = subject, LeadSourceId = leadSourceId }, AuditSettings.Json), ct);
            }

            view = (await ViewsAsync(db, row.Id, ct)).Single();
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "AllowThirdPartySource", leadSourceId, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.RowVersion));
        return TypedResults.Created((string?)null, view);
    }

    private static async Task<IResult> RemoveAsync(
        Guid tenantId, Guid leadSourceId, string? reason, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ILoggerFactory loggers, CancellationToken ct)
    {
        reason = reason?.Trim();
        if (string.IsNullOrEmpty(reason))
            return SettingsEndpoints.Invalid("reason", "Required: why the source is removed.");
        if (reason.Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        if (!IfMatch.TryRead(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();
            var row = await db.Set<ThirdPartyConsentSource>().SingleOrDefaultAsync(s => s.LeadSourceId == leadSourceId, ct);
            if (row is null)
                return Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, $"Lead source {leadSourceId} is not on the allowlist.");
            if (!row.RowVersion.AsSpan().SequenceEqual(ifMatch))
                return IfMatch.Stale();

            // The database re-checks the version: a change between this read and the delete fails there.
            db.Entry(row).Property(s => s.RowVersion).OriginalValue = ifMatch;
            db.Remove(row);
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    return IfMatch.Stale();
                }

                await db.AuditActionAsync(nameof(ThirdPartyConsentSource), row.Id, AuditSettings.OpsPrefix + "RemoveThirdPartySource",
                    JsonSerializer.Serialize(new { Operator = subject, LeadSourceId = leadSourceId }, AuditSettings.Json), ct);
            }

            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "RemoveThirdPartySource", leadSourceId, tenantId);
        return TypedResults.NoContent();
    }

    /// <summary>The allowlist (or the one row <paramref name="id"/>), with each source's name (a soft-deleted source keeps its name here).</summary>
    private static async Task<List<ThirdPartyConsentSourceView>> ViewsAsync(PlatformDbContext db, Guid? id, CancellationToken ct)
    {
        var rows = await (
                from s in db.Set<ThirdPartyConsentSource>().AsNoTracking()
                join l in db.Set<LeadSource>().IgnoreQueryFilters() on s.LeadSourceId equals l.Id
                where id == null || s.Id == id
                orderby s.ApprovedAt, s.Id
                select new { s.Id, s.LeadSourceId, l.Name, s.ApprovedAt, s.ApprovedBy, s.Reason, s.RowVersion })
            .ToListAsync(ct);
        return rows.Select(r => new ThirdPartyConsentSourceView(r.Id, r.LeadSourceId, r.Name, r.ApprovedAt, r.ApprovedBy, r.Reason,
            Convert.ToBase64String(r.RowVersion))).ToList();
    }

    private static IResult AlreadyListed() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The lead source is already on the allowlist.");

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsThirdPartyConsentEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} did {Action} on lead source {LeadSourceId} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string action, Guid leadSourceId, Guid tenantId);
}
