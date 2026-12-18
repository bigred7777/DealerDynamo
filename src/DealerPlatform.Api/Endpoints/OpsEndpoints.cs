using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity;
using DealerPlatform.Security.People;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace DealerPlatform.Api.Endpoints;

/// <summary>
/// The operator console, <c>/ops</c>: onboarding (create a tenant with its first rooftop, plan, roles and admin invite), support
/// (tenant status, feature flags, site-domain verification, inbound addresses, re-sending an invite) and the tenant list. Every
/// endpoint needs a full session of a platform operator (<see cref="AuthSetup.OperatorPolicy"/>; anyone else gets 403) and runs on
/// the platform login (dp_platform) through its own connection, which is disposed at the end of the call. Tenant-scoped calls pin
/// the tenant (and the operator's account id and IP, for the audit row) in SESSION_CONTEXT read-only. Every change writes an AuditLog
/// row <c>Ops:{operation}</c> in the tenant, with the operator's account id, in the same transaction as the change. The tenant list
/// (<see cref="Ops.OpsTenantListEndpoints"/>) has no tenant to audit into: it is logged (operator id only). Impersonation is not here: see
/// <see cref="TenantResolutionMiddleware"/>.
/// </summary>
public static partial class OpsEndpoints
{
    public sealed record OperatorResponse(Guid AccountId, string? Email);

    /// <summary>
    /// A row of the staff dealer list (Plan 5 Task 11; <see cref="Ops.OpsTenantListEndpoints"/>). <see cref="RooftopCount"/>, <see cref="Sms"/>
    /// and <see cref="Email"/> are read in the tenant's own context; when that read failed they are null and <see cref="SummaryAvailable"/> is
    /// false (the row itself still comes from <c>platform.Tenant</c>).
    /// </summary>
    public sealed record TenantSummary(
        Guid Id, string Name, string Status, DateTime? TrialEndsAt, DateTime CreatedAt, int? RooftopCount, ChannelSummary? Sms, ChannelSummary? Email,
        bool SummaryAvailable);

    /// <summary>
    /// A channel of a <see cref="TenantSummary"/>: how many rooftops the tenant has, at how many of them the channel is live (the sending gate's
    /// answer, <see cref="DealerPlatform.Crm.Onboarding.IChannelLiveStatus"/>), and whether the channel is dealer-owned (the shared rules of
    /// <see cref="DealerPlatform.Crm.Messaging.Providers.ProviderConnectionService"/>).
    /// </summary>
    public sealed record ChannelSummary(int Rooftops, int LiveRooftops, bool DealerOwned);

    public sealed record CreateTenantRequest(
        string? Name, string? PlanCode, string? RooftopName, string? DealerCode, string? TimeZone, string? AdminEmail, string? AdminDisplayName);

    /// <summary><see cref="AdminUserId"/>: the invited administrator, for re-sending the invite (<c>resendInvite</c>).</summary>
    public sealed record CreateTenantResponse(Guid TenantId, Guid AdminUserId, bool InviteSent);

    /// <summary>
    /// <see cref="Reason"/>: required, 1 to 500 characters, kept in the audit row. <see cref="TrialEndsAt"/>: only with status Trial, in
    /// the future (UTC; a value without an offset is read as UTC); any other status clears the tenant's trial end date.
    /// </summary>
    public sealed record StatusRequest(string? Status, string? Reason = null, DateTime? TrialEndsAt = null);

    /// <summary>The longest status change reason (<c>platform.usp_SetTenantStatus @Reason NVARCHAR(500)</c>).</summary>
    internal const int MaxReasonLength = 500;

    public sealed record FeatureFlagRequest(string? Module, bool? Enabled);

    public sealed record InboundAddressRequest(Guid? RooftopId, string? Kind, string? Address, string? Purpose);

    /// <summary><see cref="Token"/>: only for a Webhook address, the generated ADF token, returned this once (a bearer secret).</summary>
    public sealed record InboundAddressResponse(Guid Id, string? Token = null);

    public static IEndpointRouteBuilder MapOpsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/ops").RequireAuthorization(AuthSetup.OperatorPolicy).WithTags("Ops");
        // Names are the OpenAPI operation ids (Plan 5 Task 12); Produces documents the success body (the handlers return IResult).
        group.MapGet("/me", GetMeAsync).WithName("getCurrentOperator").Produces<OperatorResponse>();
        group.MapGet("/tenants", Ops.OpsTenantListEndpoints.ListAsync).WithName("listTenants").Produces<Ops.OpsTenantListEndpoints.TenantPage>();
        group.MapPost("/tenants", CreateTenantAsync).WithName("createTenant").Produces<CreateTenantResponse>(StatusCodes.Status201Created);
        group.MapPost("/tenants/{tenantId:guid}/status", SetStatusAsync).WithName("setTenantStatus").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/tenants/{tenantId:guid}/feature-flags", SetFeatureFlagAsync).WithName("setFeatureFlag").Produces(StatusCodes.Status204NoContent);
        group.MapPost("/tenants/{tenantId:guid}/site-domains/{siteDomainId:guid}/verify", VerifySiteDomainAsync).WithName("verifySiteDomain")
            .Produces(StatusCodes.Status204NoContent);
        group.MapPost("/tenants/{tenantId:guid}/inbound-addresses", AssignInboundAddressAsync).WithName("assignInboundAddress")
            .Produces<InboundAddressResponse>(StatusCodes.Status201Created);
        // Account recovery final fix S11: the re-send is a People write, refused with the impersonation header as the other staff People writes are.
        Ops.OpsSettingsEndpoints.RefusingImpersonation(
            group.MapPost("/tenants/{tenantId:guid}/users/{userId:guid}/invite", ResendInviteAsync).WithName("resendInvite").Produces(StatusCodes.Status204NoContent),
            "People");
        return app;
    }

    /// <summary>The signed-in operator (the console's equivalent of <c>/api/me</c>, which needs a tenant user).</summary>
    private static async Task<IResult> GetMeAsync(HttpContext context, Microsoft.AspNetCore.Identity.UserManager<IdentityAccount> users)
    {
        var account = await users.GetUserAsync(context.User);
        return account is null
            ? Problems.Result(StatusCodes.Status401Unauthorized, ProblemTypes.Unauthenticated, "Sign-in required.")
            : TypedResults.Ok(new OperatorResponse(account.Id, account.Email));
    }

    private static bool ValidAdministratorAddress(string address)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        Admin.AdminEndpoints.ValidEmail(address, errors);
        return errors.Count == 0;
    }

    private static async Task<IResult> CreateTenantAsync(
        CreateTenantRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, InvitationSender invitations,
        PeopleWriter writer, ILoggerFactory loggers, CancellationToken ct)
    {
        if (Invalid(body.Name, 100) || Invalid(body.PlanCode, 40) || Invalid(body.RooftopName, 100) || Invalid(body.DealerCode, 40)
            || Invalid(body.TimeZone, 100) || Invalid(body.AdminEmail, 320) || Invalid(body.AdminDisplayName, 100) || !body.AdminEmail!.Contains('@', StringComparison.Ordinal)
            // Final review C M9: the first administrator's address follows the invitations' rule (AdminEndpoints.ValidEmail), so no address the
            // invitations refuse (an address over the sign-in limit, a quoted or display-name form, hidden characters, the four compatibility
            // characters the fingerprint folds) can be encrypted and fingerprinted through this path. Same 400 as before.
            || !ValidAdministratorAddress(body.AdminEmail))
            return Problems.Validation("name, planCode, rooftopName, dealerCode, timeZone, adminEmail (an address) and adminDisplayName are required.");

        var subject = Subject(context);
        var log = Logger(loggers);
        var tenantId = Guid.NewGuid();
        var adminUserId = PeopleWriter.NewId();
        var adminEmail = body.AdminEmail.Trim();
        var adminName = body.AdminDisplayName!.Trim();
        byte[] token;
        EncryptedPerson admin;
        try
        {
            // People data encryption (E6): the first administrator is encrypted under the new dealership's data key, bound to their id,
            // before the dealership exists; this creates the dealership's data key and fingerprint key first. If the procedure then fails
            // (an unknown plan or time zone), those two key rows stay behind for a dealership that never existed: accepted (Task 9 documents
            // it, and the people verification lists key rows without a dealership). The ids are new, so they are never reused.
            admin = await writer.EncryptAsync(tenantId, adminUserId, adminEmail, adminName, ct);
        }
        catch (ArgumentException)
        {
            // The address has no fingerprint (ill-formed Unicode): refused like any other unusable value.
            return Problems.Validation("name, planCode, rooftopName, dealerCode, timeZone, adminEmail (an address) and adminDisplayName are required.");
        }
        catch (CryptographicException e)
        {
            return Admin.AdminEndpoints.PeopleKeyUnusable(loggers, "CreateTenant", tenantId, e);
        }

        try
        {
            // A dedicated connection, opened WITHOUT a tenant: usp_CreateTenantV2 pins the new tenant in SESSION_CONTEXT read-only, so this
            // connection is bound to it from then on. Disposed at the end of this block; the pool's sp_reset_connection clears
            // SESSION_CONTEXT (read-only keys included) before the physical connection serves anyone else.
            await using var connection = await OpenAsync(connections, null, subject, request, ct);
            await using var command = new SqlCommand("platform.usp_CreateTenantV2", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add(new SqlParameter("@TenantId", SqlDbType.UniqueIdentifier) { Value = tenantId });
            command.Parameters.Add(new SqlParameter("@AdminUserId", SqlDbType.UniqueIdentifier) { Value = adminUserId });
            command.Parameters.Add(new SqlParameter("@Name", SqlDbType.NVarChar, 100) { Value = body.Name!.Trim() });
            command.Parameters.Add(new SqlParameter("@PlanCode", SqlDbType.NVarChar, 40) { Value = body.PlanCode!.Trim() });
            command.Parameters.Add(new SqlParameter("@RooftopName", SqlDbType.NVarChar, 100) { Value = body.RooftopName!.Trim() });
            command.Parameters.Add(new SqlParameter("@DealerCode", SqlDbType.NVarChar, 40) { Value = body.DealerCode!.Trim() });
            command.Parameters.Add(new SqlParameter("@TimeZone", SqlDbType.NVarChar, 100) { Value = body.TimeZone!.Trim() });
            command.Parameters.Add(new SqlParameter("@AdminEmailEncrypted", SqlDbType.VarBinary, -1) { Value = admin.EmailEncrypted });
            command.Parameters.Add(new SqlParameter("@AdminDisplayNameEncrypted", SqlDbType.VarBinary, -1) { Value = admin.DisplayNameEncrypted });
            command.Parameters.Add(new SqlParameter("@AdminEncryptionKeyId", SqlDbType.NVarChar, 100) { Value = admin.EncryptionKeyId });
            command.Parameters.Add(new SqlParameter("@AdminEmailFingerprint", SqlDbType.Binary, 32) { Value = admin.EmailFingerprint });
            var raw = command.Parameters.Add(new SqlParameter("@InviteToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output });
            await command.ExecuteNonQueryAsync(ct);
            token = (byte[])raw.Value;
        }
        catch (SqlException e) when (Map(e) is { } problem)
        {
            return problem;
        }
        LogCreated(log, subject, tenantId);

        // The tenant exists now; a failed email does not undo it (the operator re-sends the invite). The shared sender logs a failure.
        var sent = await invitations.SendAsync(InvitationSender.Prepared(tenantId, adminUserId, adminEmail, token)) == InvitationOutcome.Sent;
        return TypedResults.Created($"/ops/tenants/{tenantId:D}", new CreateTenantResponse(tenantId, adminUserId, sent));
    }

    private static async Task<IResult> SetStatusAsync(
        Guid tenantId, StatusRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ITenantSettingsCache settings, TimeProvider time, ILoggerFactory loggers, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Invalid(body.Status, 32))
            errors["status"] = "Required: Trial, Active, Suspended or Closed.";
        if (Invalid(body.Reason, MaxReasonLength))
            errors["reason"] = $"Required, 1 to {MaxReasonLength} characters.";
        // Any letter case, sent on as the enum's exact name (the procedure's check follows the database collation, and the stored value
        // must parse as TenantStatus). A value that is no status name goes through unchanged: the procedure answers 50064.
        var status = body.Status?.Trim();
        status = Enum.GetNames<DealerPlatform.Data.Platform.TenantStatus>().FirstOrDefault(n => string.Equals(n, status, StringComparison.OrdinalIgnoreCase)) ?? status;
        DateTime? trialEndsAt = body.TrialEndsAt is { } ends ? AsUtc(ends) : null;
        if (trialEndsAt is { } end)
        {
            if (!string.Equals(status, nameof(DealerPlatform.Data.Platform.TenantStatus.Trial), StringComparison.Ordinal))
                errors["trialEndsAt"] = "Only with status Trial.";
            else if (end <= time.GetUtcNow().UtcDateTime)
                errors["trialEndsAt"] = "Must be in the future.";
        }
        if (errors.Count > 0)
            return InvalidFields(errors);

        var subject = Subject(context);
        try
        {
            await using var connection = await OpenAsync(connections, tenantId, subject, request, ct);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using (var command = new SqlCommand("platform.usp_SetTenantStatus", connection, tx) { CommandType = CommandType.StoredProcedure })
            {
                command.Parameters.Add(new SqlParameter("@Status", SqlDbType.NVarChar, 32) { Value = status! });
                command.Parameters.Add(new SqlParameter("@Reason", SqlDbType.NVarChar, MaxReasonLength) { Value = body.Reason!.Trim() });
                command.Parameters.Add(new SqlParameter("@TrialEndsAt", SqlDbType.DateTime2) { Scale = 3, Value = (object?)trialEndsAt ?? DBNull.Value });
                await command.ExecuteNonQueryAsync(ct);
            }
            // Plan 5 Task 4: a change to Trial or Active releases the leads held while the tenant was not active, in the same transaction
            // as the change (scheduling an existing job again only moves its due time; the job does nothing when no lead is held).
            if (Enum.TryParse<DealerPlatform.Data.Platform.TenantStatus>(status, ignoreCase: false, out var changedTo)
                && DealerPlatform.Crm.Tenancy.TenantAvailability.IsActive(changedTo))
            {
                await using var db = Ops.OpsSettingsEndpoints.Context(connection, tenantId, request);
                await db.Database.UseTransactionAsync(tx, ct);
                await new DealerPlatform.Messaging.Scheduling.SqlJobScheduler(db).ScheduleAsync(
                    DealerPlatform.Crm.Contracts.CrmEvents.ReleaseHeldLeadsJob, tenantId, time.GetUtcNow().UtcDateTime, ct);
            }
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (Map(e) is { } problem)
        {
            return problem;
        }
        var log = Logger(loggers);
        LogChanged(log, subject, "SetTenantStatus", tenantId);
        await InvalidateAsync(settings, tenantId, log);
        return TypedResults.NoContent();
    }

    /// <summary>A UTC instant: Local converted, Unspecified (no offset in the JSON) read as UTC.</summary>
    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    private static async Task<IResult> SetFeatureFlagAsync(
        Guid tenantId, FeatureFlagRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ITenantSettingsCache settings, ILoggerFactory loggers, CancellationToken ct)
    {
        if (Invalid(body.Module, 32) || body.Enabled is null)
            return Problems.Validation("module and enabled are required.");
        var subject = Subject(context);
        try
        {
            await using var connection = await OpenAsync(connections, tenantId, subject, request, ct);
            await using var command = new SqlCommand("platform.usp_SetFeatureFlag", connection) { CommandType = CommandType.StoredProcedure };
            command.Parameters.Add(new SqlParameter("@Module", SqlDbType.NVarChar, 32) { Value = body.Module!.Trim() });
            command.Parameters.Add(new SqlParameter("@Enabled", SqlDbType.Bit) { Value = body.Enabled.Value });
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (SqlException e) when (Map(e) is { } problem)
        {
            return problem;
        }
        var log = Logger(loggers);
        LogChanged(log, subject, "SetFeatureFlag", tenantId);
        await InvalidateAsync(settings, tenantId, log);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> VerifySiteDomainAsync(
        Guid tenantId, Guid siteDomainId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, ILoggerFactory loggers,
        CancellationToken ct)
    {
        var subject = Subject(context);
        try
        {
            await using var connection = await OpenAsync(connections, tenantId, subject, request, ct);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using (var command = new SqlCommand("web.usp_VerifySiteDomain", connection, tx) { CommandType = CommandType.StoredProcedure })
            {
                command.Parameters.Add(new SqlParameter("@SiteDomainId", SqlDbType.UniqueIdentifier) { Value = siteDomainId });
                await command.ExecuteNonQueryAsync(ct);
            }
            await AuditAsync(connection, tx, tenantId, request, "SiteDomain", siteDomainId, "VerifySiteDomain", new { Operator = subject }, ct);
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (Map(e) is { } problem)
        {
            return problem;
        }
        LogChanged(Logger(loggers), subject, "VerifySiteDomain", tenantId);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> AssignInboundAddressAsync(
        Guid tenantId, InboundAddressRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.RooftopId is not { } rooftopId || Invalid(body.Kind, 32) || Invalid(body.Purpose, 40))
            return Problems.Validation("rooftopId, kind and purpose are required.");
        if (!Enum.TryParse<DealerPlatform.Data.Integration.InboundAddressKind>(body.Kind, ignoreCase: false, out var kind) || !Enum.IsDefined(kind))
            return Problems.Validation("kind must be Email, Sms or Webhook.");
        // Final review M4: a Webhook address is the ADF bearer token; the server generates it (32 random bytes) and returns it once.
        var webhook = kind == DealerPlatform.Data.Integration.InboundAddressKind.Webhook;
        if (webhook && body.Address is not null)
            return Problems.Validation("address must be omitted for a Webhook address: the server generates the token.");
        if (!webhook && Invalid(body.Address, 320))
            return Problems.Validation("address is required for an Email or Sms address.");
        var address = webhook ? NewAdfToken() : body.Address!.Trim();

        var subject = Subject(context);
        Guid addressId;
        try
        {
            await using var connection = await OpenAsync(connections, tenantId, subject, request, ct);
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using (var command = new SqlCommand("integration.usp_AssignInboundAddress", connection, tx) { CommandType = CommandType.StoredProcedure })
            {
                command.Parameters.Add(new SqlParameter("@RooftopId", SqlDbType.UniqueIdentifier) { Value = rooftopId });
                command.Parameters.Add(new SqlParameter("@Kind", SqlDbType.NVarChar, 32) { Value = kind.ToString() });
                command.Parameters.Add(new SqlParameter("@Address", SqlDbType.NVarChar, 320) { Value = address });
                command.Parameters.Add(new SqlParameter("@Purpose", SqlDbType.NVarChar, 40) { Value = body.Purpose!.Trim() });
                var id = command.Parameters.Add(new SqlParameter("@InboundAddressId", SqlDbType.UniqueIdentifier) { Direction = ParameterDirection.Output });
                await command.ExecuteNonQueryAsync(ct);
                addressId = (Guid)id.Value;
            }
            await AuditAsync(connection, tx, tenantId, request, "InboundAddress", addressId, "AssignInboundAddress",
                new { RooftopId = rooftopId, Kind = kind.ToString(), Address = webhook ? RedactToken(address) : address.ToLowerInvariant(), Purpose = body.Purpose!.Trim(), Operator = subject }, ct);
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (Map(e) is { } problem)
        {
            return problem;
        }
        LogChanged(Logger(loggers), subject, "AssignInboundAddress", tenantId);
        return TypedResults.Created($"/ops/tenants/{tenantId:D}/inbound-addresses/{addressId:D}", new InboundAddressResponse(addressId, webhook ? address : null));
    }

    /// <summary>A new ADF token: 32 random bytes as 64 lower-case hex characters (inbound addresses are stored lower-case).</summary>
    internal static string NewAdfToken() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

    /// <summary>What the audit row keeps of a Webhook token (final review M9): a SHA-256 prefix, enough to tell tokens apart, never the token.</summary>
    internal static string RedactToken(string token) =>
        "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))[..12];

    /// <summary>
    /// <c>resendInvite</c>: a new invitation for a user of the tenant who is still awaiting one (the earlier unused link stops working), audited
    /// <c>Ops:ResendInvite</c> in the same transaction, then emailed through the shared <see cref="InvitationSender"/> after commit. 204 when
    /// sent; 502 <c>invite-email-failed</c> when the email could not be sent (the invitation stands: re-send later); 404 for an unknown tenant or
    /// no such user in the tenant; 409 <c>tenant-closed</c> for a Closed tenant (account recovery Task 2); 409 when the user is not awaiting an
    /// invitation. Runs as every People write of the dealership does (<see cref="Admin.AdminEndpoints.PeopleLockedAsync"/>): under the
    /// dealership's People lock (503 <c>service-unavailable</c> when it is not granted in time), with the person read <c>WITH (UPDLOCK)</c>, and
    /// run again from the lock when an invitation being accepted at the same moment makes it a deadlock victim (503 after the last attempt).
    /// </summary>
    private static async Task<IResult> ResendInviteAsync(
        Guid tenantId, Guid userId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, InvitationSender invitations,
        ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = Subject(context);
        PreparedInvitation? invitation = null;
        IResult? problem;
        try
        {
            await using var connection = await OpenAsync(connections, tenantId, subject, request, ct);
            await using var db = OperatorContext(connection, tenantId, request);
            problem = await Admin.AdminEndpoints.PeopleLockedAsync(db, tenantId, async tx =>
            {
                invitation = null;
                if (await Ops.OpsPeopleEndpoints.TenantRefusalAsync(db, tenantId, ct) is { } refused)
                    return refused;
                // The person first, as the dealer's send again does: an acceptance at the same moment waits, or makes this a deadlock victim.
                if (await Admin.AdminEndpoints.LockPersonAsync(db, tenantId, userId, ct) is null)
                    return NotFound();
                // Revokes the user's earlier unused invites (only the latest link works); 50045 when not awaiting one.
                var prepared = await invitations.PrepareAsync(db, userId, ct) ?? throw new InvalidOperationException("The person was not found in their own dealership.");
                await db.AuditActionAsync("User", userId, AuditSettings.OpsPrefix + "ResendInvite", JsonSerializer.Serialize(new { Operator = subject }, AuditSettings.Json), ct);
                await tx.CommitAsync(ct);
                invitation = prepared;
                return null;
            }, Ops.OpsPeopleEndpoints.PeopleBusy, Logger(loggers), ct);
        }
        catch (SqlException e) when (Map(e) is { } mapped)
        {
            return mapped;
        }
        if (problem is not null)
            return problem;
        LogChanged(Logger(loggers), subject, "ResendInvite", tenantId);
        // The invite is committed (and audited); a failed email is the mail service's problem: 502, and the operator re-sends.
        return await invitations.SendAsync(invitation!) == InvitationOutcome.Sent
            ? TypedResults.NoContent()
            : Problems.Result(StatusCodes.Status502BadGateway, ProblemTypes.InviteEmailFailed, "The invite email could not be sent.",
                "The invite was created; re-send it later.");
    }

    /// <summary>
    /// A new connection on the platform login. SESSION_CONTEXT, read-only: <c>OperatorSubject</c> and <c>IpAddress</c> (what the
    /// operator procedures put in their audit rows) and, when given, <c>TenantId</c>. Never <c>UserId</c>: operators are not tenant users.
    /// </summary>
    internal static async Task<SqlConnection> OpenAsync(ApiConnectionStrings connections, Guid? tenantId, string subject, IRequestInfo request, CancellationToken ct)
    {
        var connection = new SqlConnection(connections.Platform);
        try
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "EXEC sys.sp_set_session_context @key = N'OperatorSubject', @value = @s, @read_only = 1;";
            command.Parameters.Add(new SqlParameter("@s", SqlDbType.NVarChar, 200) { Value = subject });
            if (request.IpAddress is { } ip)
            {
                command.CommandText += "EXEC sys.sp_set_session_context @key = N'IpAddress', @value = @ip, @read_only = 1;";
                command.Parameters.Add(new SqlParameter("@ip", SqlDbType.NVarChar, 45) { Value = ip });
            }
            if (tenantId is { } t)
            {
                command.CommandText += "EXEC sys.sp_set_session_context @key = N'TenantId', @value = @t, @read_only = 1;";
                command.Parameters.Add(new SqlParameter("@t", SqlDbType.UniqueIdentifier) { Value = t });
            }
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// A context on <paramref name="connection"/> (already open, with its SESSION_CONTEXT), as <paramref name="tenantId"/>. The context's
    /// tenant interceptor never runs on an open connection, and the context does not own the connection: it leaves it open.
    /// </summary>
    private static PlatformDbContext OperatorContext(SqlConnection connection, Guid tenantId, IRequestInfo request) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connection).Options, new OperatorTenant(tenantId), request);

    /// <summary>The <c>Ops:{operation}</c> audit row, through the shared audit path, on <paramref name="connection"/> inside <paramref name="tx"/>.</summary>
    private static async Task AuditAsync(
        SqlConnection connection, SqlTransaction tx, Guid tenantId, IRequestInfo request, string entityType, Guid entityId, string operation, object details,
        CancellationToken ct)
    {
        // The connection is already open (with its SESSION_CONTEXT), so the context's tenant interceptor never runs; the context
        // does not own the connection and leaves it open.
        await using var db = OperatorContext(connection, tenantId, request);
        await db.Database.UseTransactionAsync(tx, ct);
        await db.AuditActionAsync(entityType, entityId, AuditSettings.OpsPrefix + operation, JsonSerializer.Serialize(details, AuditSettings.Json), ct);
    }

    /// <summary>The settings change committed; a failed invalidation (Redis down) is logged, and the 30 s + 30 s cache TTLs bound staleness.</summary>
    private static async Task InvalidateAsync(ITenantSettingsCache settings, Guid tenantId, ILogger log)
    {
        try
        {
            await settings.InvalidateAsync(tenantId, CancellationToken.None);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            LogInvalidationFailed(log, e, tenantId);
        }
    }

    internal static string Subject(HttpContext context) =>
        context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("An operator session has no account id.");

    private static bool Invalid(string? value, int maxLength) => string.IsNullOrWhiteSpace(value) || value.Trim().Length > maxLength;

    /// <summary>400 naming the invalid fields with what is wrong (never the submitted values).</summary>
    private static IResult InvalidFields(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    private static IResult NotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The tenant or record was not found.");

    /// <summary>The procedures' documented errors as problems; anything else stays a 500.</summary>
    private static IResult? Map(SqlException e) => e.Number switch
    {
        50041 => NotFound(),
        50045 => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The user is not awaiting an invite."),
        2601 or 2627 => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The value is already in use."),
        547 => Problems.Validation("A value is not valid (for example an address that is not normalised, or a rooftop of another tenant)."),
        50061 => Problems.Validation("Unknown plan."),
        50062 => Problems.Validation("Unknown time zone."),
        50063 => Problems.Validation("A required value is missing."),
        50064 => Problems.Validation("status must be Trial, Active, Suspended or Closed."),
        50065 => Problems.Validation("module must be Crm, Websites or Dms."),
        50075 => InvalidFields(new Dictionary<string, string>(StringComparer.Ordinal) { ["reason"] = $"Required, 1 to {MaxReasonLength} characters." }),
        50076 => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.TenantClosed, "The tenant is closed.", "A closed tenant's status cannot change."),
        _ => null,
    };

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsEndpoints).FullName!);

    internal sealed record OperatorTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} created tenant {TenantId}")]
    private static partial void LogCreated(ILogger logger, string operatorId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId}: {Operation} on tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string operation, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not invalidate the cached settings of tenant {TenantId}; they refresh within 60 s")]
    private static partial void LogInvalidationFailed(ILogger logger, Exception exception, Guid tenantId);
}
