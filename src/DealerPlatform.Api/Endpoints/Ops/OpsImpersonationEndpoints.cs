using System.Data;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// <c>/ops/tenants/{tenantId}/impersonation</c> (Plan 5 Task 6): impersonation sessions, which let the operator who started one write as
/// the tenant on endpoints marked <see cref="ImpersonatedWriteMetadata"/> (see <see cref="TenantResolutionMiddleware"/> and
/// <see cref="ImpersonationSessions"/>). Same conventions as <see cref="OpsEndpoints"/>: a full operator session
/// (<see cref="AuthSetup.OperatorPolicy"/>), the platform login on its own connection with the tenant, operator id and IP pinned read-only in
/// SESSION_CONTEXT (so <c>platform.ImpersonationSession</c> is read and written as the tenant, under RLS), the impersonation header refused
/// (403), and an <c>Ops:</c> audit row in the same transaction as each change. Those rows carry tier Operator, the session's reason, the
/// acting operator's id and the session id in their columns; the reason is never logged.
/// <list type="bullet">
/// <item><c>POST</c>, body <c>{reason}</c> (required, 1 to 500 characters): 201 <c>{sessionId, expiresAt}</c>, expiring
/// <see cref="ImpersonationSessions.DefaultLifetime"/> from now. Unknown tenant: 404. Closed tenant: 409 <c>tenant-closed</c>. Audited
/// <c>Ops:ImpersonationStart</c>.</item>
/// <item><c>POST /{sessionId}/renew</c>: 200 <c>{expiresAt}</c> = min(now + 30 min, start + 8 h). Only the operator who started it (403
/// otherwise). Ended, expired (<c>ExpiresAt</c> passed: never revived) or past the maximum: 409 <c>impersonation-expired</c>. Closed tenant: 409 <c>tenant-closed</c>. Unknown: 404. Audited
/// <c>Ops:ImpersonationRenew</c>.</item>
/// <item><c>DELETE /{sessionId}</c>: 204, sets <c>EndedAt</c> (any operator may end a session: ending only takes access away). Already
/// ended: 204, nothing changes. Unknown: 404. Audited <c>Ops:ImpersonationEnd</c>.</item>
/// <item><c>GET</c> (Plan 7 Task 1): the dealer's open sessions (started, not ended, not expired by the app clock), newest first,
/// <c>[{sessionId, startedAt, expiresAt, mine}]</c>; <c>mine</c> is whether the calling operator started it (exact account id). Never the
/// operator's id or name, nor the reason. Read under RLS as that dealer, so another dealer's sessions never appear. Unknown tenant: 404. A
/// Closed dealer: none (its sessions can no longer be used). Not audited (a read that changes nothing).</item>
/// </list>
/// </summary>
public static partial class OpsImpersonationEndpoints
{
    public sealed record StartImpersonationRequest(string? Reason);

    public sealed record StartImpersonationResponse(Guid SessionId, DateTime ExpiresAt);

    public sealed record RenewImpersonationResponse(DateTime ExpiresAt);

    /// <summary>An open session as staff find it (Plan 7 Task 1): no operator id, name or reason.</summary>
    public sealed record ImpersonationSessionView(Guid SessionId, DateTime StartedAt, DateTime ExpiresAt, bool Mine);

    public static IEndpointRouteBuilder MapOpsImpersonationEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/impersonation", "Impersonation sessions");
        group.MapGet("", ListAsync).WithName("listImpersonationSessions").Produces<List<ImpersonationSessionView>>();
        group.MapPost("", StartAsync).WithName("startImpersonation").Produces<StartImpersonationResponse>(StatusCodes.Status201Created);
        group.MapPost("/{sessionId:guid}/renew", RenewAsync).WithName("renewImpersonation").Produces<RenewImpersonationResponse>();
        group.MapDelete("/{sessionId:guid}", EndAsync).WithName("endImpersonation").Produces(StatusCodes.Status204NoContent);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, ImpersonationSessions sessions,
        CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        var status = await db.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);
        if (status is null)
            return OpsSettingsEndpoints.TenantNotFound();
        if (status == TenantStatus.Closed)
            return TypedResults.Ok(new List<ImpersonationSessionView>());

        var now = sessions.UtcNow;
        var rows = await db.Set<ImpersonationSession>().AsNoTracking()
            .Where(s => s.TenantId == tenantId && s.EndedAt == null && s.StartedAt <= now && s.ExpiresAt > now)
            .OrderByDescending(s => s.StartedAt).ThenByDescending(s => s.Id)
            // Never the reason; the operator id only to compare with the caller's.
            .Select(s => new { s.Id, s.StartedAt, s.ExpiresAt, s.OperatorSubject })
            .ToListAsync(ct);
        return TypedResults.Ok(rows.Select(s => new ImpersonationSessionView(s.Id, Utc(s.StartedAt), Utc(s.ExpiresAt),
            string.Equals(s.OperatorSubject, subject, StringComparison.Ordinal))).ToList());
    }

    private static async Task<IResult> StartAsync(
        Guid tenantId, StartImpersonationRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ImpersonationSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        var reason = body.Reason?.Trim();
        if (string.IsNullOrEmpty(reason) || reason.Length > ImpersonationSessions.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"Required, 1 to {ImpersonationSessions.MaxReasonLength} characters.");

        var subject = OpsEndpoints.Subject(context);
        var now = sessions.UtcNow;
        var session = new ImpersonationSession
        {
            Id = Guid.NewGuid(), TenantId = tenantId, OperatorSubject = subject, Reason = reason, StartedAt = now,
            ExpiresAt = now + ImpersonationSessions.DefaultLifetime,
        };

        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using var db = Context(connection, tenantId, request, subject, session);
            await db.Database.UseTransactionAsync(tx, ct);
            var status = await db.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => (TenantStatus?)t.Status).SingleOrDefaultAsync(ct);
            if (status is null)
                return OpsSettingsEndpoints.TenantNotFound();
            if (status == TenantStatus.Closed)
                return Closed();

            db.Add(session);
            await db.SaveChangesAsync(ct);
            await AuditAsync(db, session, "ImpersonationStart", subject, ct);
            await tx.CommitAsync(ct);
        }
        LogChanged(Logger(loggers), subject, "ImpersonationStart", session.Id, tenantId);
        return TypedResults.Created($"/ops/tenants/{tenantId:D}/impersonation/{session.Id:D}",
            new StartImpersonationResponse(session.Id, Utc(session.ExpiresAt)));
    }

    private static async Task<IResult> RenewAsync(
        Guid tenantId, Guid sessionId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ImpersonationSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        DateTime expiresAt;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using var probe = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await probe.Database.UseTransactionAsync(tx, ct);
            var session = await probe.Set<ImpersonationSession>().SingleOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct);
            if (session is null)
                return SessionNotFound();
            if (!string.Equals(session.OperatorSubject, subject, StringComparison.Ordinal))
                return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Only the operator who started the session can renew it.");
            // Once ended or expired the session is over (a lapsed session is never revived: staff start a new one with a new reason).
            var now = sessions.UtcNow;
            if (session.EndedAt is not null || session.ExpiresAt <= now || ImpersonationSessions.RenewedExpiry(session.StartedAt, now) is not { } renewed)
                return Expired();
            if (await probe.Set<Tenant>().Where(t => t.Id == tenantId).Select(t => t.Status).SingleAsync(ct) == TenantStatus.Closed)
                return Closed();

            session.ExpiresAt = renewed;
            try
            {
                await probe.SaveChangesAsync(ct); // RowVersion: a concurrent end or renew fails here
            }
            catch (DbUpdateConcurrencyException)
            {
                return Expired();
            }
            await using var db = Context(connection, tenantId, request, subject, session);
            await db.Database.UseTransactionAsync(tx, ct);
            await AuditAsync(db, session, "ImpersonationRenew", subject, ct);
            await tx.CommitAsync(ct);
            expiresAt = session.ExpiresAt;
        }
        LogChanged(Logger(loggers), subject, "ImpersonationRenew", sessionId, tenantId);
        return TypedResults.Ok(new RenewImpersonationResponse(Utc(expiresAt)));
    }

    private static async Task<IResult> EndAsync(
        Guid tenantId, Guid sessionId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ImpersonationSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await using var probe = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await probe.Database.UseTransactionAsync(tx, ct);
            var session = await probe.Set<ImpersonationSession>().SingleOrDefaultAsync(s => s.Id == sessionId && s.TenantId == tenantId, ct);
            if (session is null)
                return SessionNotFound();
            if (session.EndedAt is not null)
                return TypedResults.NoContent();

            var now = sessions.UtcNow;
            session.EndedAt = now < session.StartedAt ? session.StartedAt : now;
            try
            {
                await probe.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Renewed or ended meanwhile: the caller ends it again.
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The session changed meanwhile; end it again.");
            }
            await using var db = Context(connection, tenantId, request, subject, session);
            await db.Database.UseTransactionAsync(tx, ct);
            await AuditAsync(db, session, "ImpersonationEnd", subject, ct);
            await tx.CommitAsync(ct);
        }
        LogChanged(Logger(loggers), subject, "ImpersonationEnd", sessionId, tenantId);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// A context on the operator connection whose audit rows are attributed to the session: tier Operator, the session's reason, the acting
    /// operator (<paramref name="actingOperator"/>, who may differ from the session's when ending it) and the session id.
    /// </summary>
    private static PlatformDbContext Context(SqlConnection connection, Guid tenantId, RequestTenantContext request, string actingOperator, ImpersonationSession session) =>
        OpsSettingsEndpoints.Context(connection, tenantId, new SessionAudit(request.IpAddress, actingOperator, session.Id, session.Reason));

    private static Task AuditAsync(PlatformDbContext db, ImpersonationSession session, string operation, string actingOperator, CancellationToken ct) =>
        db.AuditActionAsync(nameof(ImpersonationSession), session.Id, AuditSettings.OpsPrefix + operation, JsonSerializer.Serialize(new
        {
            Operator = actingOperator,
            SessionOperator = session.OperatorSubject,
            SessionId = session.Id,
            session.StartedAt,
            session.ExpiresAt,
            session.EndedAt,
        }, AuditSettings.Json), ct);

    private sealed record SessionAudit(string? IpAddress, string? OperatorSubject, Guid? ImpersonationSessionId, string? ImpersonationReason) : IRequestInfo;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static IResult Closed() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.TenantClosed, "The tenant is closed.", "A closed dealership can only be viewed, never changed.");

    private static IResult Expired() =>
        Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ImpersonationExpired, "The impersonation session has ended or reached its maximum length.",
            "Start a new session.");

    private static IResult SessionNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The tenant or session was not found.");

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsImpersonationEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Operator {OperatorId}: {Operation} of impersonation session {ImpersonationSessionId} on tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string operation, Guid impersonationSessionId, Guid tenantId);
}
