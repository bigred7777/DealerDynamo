using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// <c>/ops/tenants/{tenantId}/connections</c>: messaging provider connections and their write-only secrets (Plan 4 Task 5, spec 7.3). Same
/// conventions as <see cref="OpsSettingsEndpoints"/>: a full operator session, the platform login (dp_platform) on its own connection with
/// the tenant pinned read-only in SESSION_CONTEXT, impersonation refused (403, so an impersonating operator never sets a secret nor sees a
/// hint), every write audited with tier Operator in the same transaction as the change, plus an <c>Ops:</c> row naming the operator. Writes
/// go through <see cref="ProviderConnectionService"/>.
/// <list type="bullet">
/// <item><c>GET</c>: the tenant's connections, with <c>secretVersion</c>, <c>secretHint</c> (last 4, or <c>****</c>) and <c>secretSetAt</c>,
/// never a secret. Unknown tenant: 404.</item>
/// <item><c>POST</c>, body <c>{rooftopId?, provider, channel, config?, ownership?}</c>: a Draft connection (Twilio/Sms or SendGrid/Email; config a JSON
/// object of at most 4000 characters with no secret-looking key). 201 with the connection and its ETag, plus (Plan 4 Task 9) its webhook route
/// key, shown only here. 400 / 404 (tenant or rooftop). Plan 5 Task 7: <c>ownership</c> <c>Platform</c> (default) or <c>Dealer</c> must match the
/// channel's dealer-owned entitlement (409 <c>account-mode-mismatch</c>, reason code in <c>reasonCode</c>); a dealer-owned Twilio config names
/// <c>accountSid</c>.</item>
/// <item><c>PUT /{connectionId}/secret</c>, body <c>{credentials}</c>: stores a new secret version (the previous one stays valid for webhook
/// verification for 24 h). If-Match required (428 / 412). Credentials by provider (Twilio: <c>twilioAuthToken</c>, optional API key pair;
/// SendGrid: <c>sendGridApiKey</c>); another provider's field: 400. 204 with the new ETag. The body is never echoed or logged. Plan 5 Task 7:
/// a dealer-owned connection's keys are first verified with the provider (<see cref="ProviderKeyVerifier"/>); refused keys store nothing and
/// answer 400 with the reason code in <c>errors.credentials</c> (<c>twilio-auth-failed</c>, <c>sendgrid-scope-missing</c>, <c>provider-unreachable</c>...),
/// keys of another account 409 <c>account-changed</c>; the refusal is recorded in <c>LastError</c> and audited (<c>Ops:PutConnectionSecretRefused</c>),
/// and its response carries the connection's new ETag (for a retry with corrected keys).</item>
/// <item><c>POST /{connectionId}/status</c>, body <c>{status, reason}</c>: Active (needs a secret; 409 while another connection is active for
/// the same rooftop-or-tenant and channel) or Disabled. Reason required (it lands on the audit rows). If-Match required. 204 with the new ETag.</item>
/// <item><c>POST /{connectionId}/stop-reply</c>, body <c>{providerHandlesStopReply, reason}</c> (Plan 6 Task 2): whether the provider answers STOP
/// itself (then the platform sends no STOP confirmation of its own), changed after creation. A Twilio connection only (else 400 on
/// <c>providerHandlesStopReply</c>), platform- or dealer-owned, in any status but Disabled (409 <c>connection-disabled</c>). The value is required
/// (missing or null: 400, never read as false); reason 1 to 500 characters after trimming. If-Match required. 204 with the connection's ETag,
/// also when the value was already the requested one (then nothing is written or audited); a change is audited
/// (<c>Ops:SetProviderHandlesStopReply</c> with the operator, the old and new value and the reason). Only that config member changes.</item>
/// </list>
/// </summary>
public static partial class OpsConnectionEndpoints
{
    /// <summary>The create body. <see cref="Ownership"/> (Plan 5 Task 7): <c>Platform</c> (default) or <c>Dealer</c>, matching the channel's mode.</summary>
    public sealed record OpsCreateConnectionRequest(Guid? RooftopId, string? Provider, string? Channel, JsonElement? Config, string? Ownership = null);

    public sealed record OpsPutConnectionSecretRequest(ProviderCredentials? Credentials);

    public sealed record OpsSetConnectionStatusRequest(string? Status, string? Reason);

    /// <summary>The stop-reply body (Plan 6 Task 2). Nullable so a missing value is refused, never read as false.</summary>
    public sealed record OpsSetProviderHandlesStopReplyRequest(bool? ProviderHandlesStopReply, string? Reason);

    /// <summary>
    /// A connection as operators see it: the secret's version and hint, never the secret. <see cref="WebhookRouteKey"/> (Plan 4 Task 9) only
    /// in the 201 of the create: the connection's webhook route key (for <c>/webhooks/twilio/{routeKey}/sms|status</c>), shown once; only its
    /// hash and ciphertext are stored. <see cref="ProviderHandlesStopReply"/> (Plan 6 Task 2): a Twilio connection's STOP-reply setting as the
    /// senders read it; null for SendGrid.
    /// </summary>
    public sealed record ConnectionView(
        Guid Id, Guid? RooftopId, string Provider, string Channel, string Ownership, JsonElement Config, string Status, DateTime? LastVerifiedAt,
        string? LastError, int SecretVersion, string? SecretHint, DateTime? SecretSetAt, string? SecretSetBy, DateTime CreatedAt, string RowVersion,
        bool? ProviderHandlesStopReply)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? WebhookRouteKey { get; init; }
    }

    public static IEndpointRouteBuilder MapOpsConnectionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/connections", "Connections");
        group.MapGet("", ListAsync).WithName("opsListConnections").Produces<List<ConnectionView>>();
        group.MapPost("", CreateAsync).WithName("createConnection").Produces<ConnectionView>(StatusCodes.Status201Created).WithETag(StatusCodes.Status201Created);
        // A refused dealer-owned key answers 400 (or 409) with the connection's new ETag too, for a retry.
        group.MapPut("/{connectionId:guid}/secret", PutSecretAsync).WithName("opsPutConnectionSecret").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent, StatusCodes.Status400BadRequest);
        group.MapPost("/{connectionId:guid}/status", SetStatusAsync).WithName("setConnectionStatus").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent);
        group.MapPost("/{connectionId:guid}/stop-reply", SetProviderHandlesStopReplyAsync).WithName("setProviderHandlesStopReply")
            .Produces(StatusCodes.Status204NoContent).WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent);
        return app;
    }

    private static async Task<IResult> ListAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, ProviderConnectionService service,
        CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();
        return TypedResults.Ok((await service.ListAsync(db, ct)).Select(View).ToList());
    }

    private static async Task<IResult> CreateAsync(
        Guid tenantId, OpsCreateConnectionRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        ProviderConnectionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!TryParse<ProviderKind>(body.Provider, out var provider))
            return SettingsEndpoints.Invalid("provider", "Must be Twilio or SendGrid.");
        if (!TryParse<ProviderChannel>(body.Channel, out var channel))
            return SettingsEndpoints.Invalid("channel", "Must be Sms or Email.");
        var ownership = ConnectionOwnership.Platform;
        if (body.Ownership is not null && !TryParse(body.Ownership, out ownership))
            return SettingsEndpoints.Invalid("ownership", "Must be Platform or Dealer.");

        var subject = OpsEndpoints.Subject(context);
        ConnectionView view;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
            {
                var result = await service.CreateAsync(db, tenantId, body.RooftopId, provider, channel, body.Config, ownership, ct);
                if (result is not ConnectionWriteResult.Ok ok)
                    return Respond(result, context.Response);
                await db.AuditActionAsync(nameof(ProviderConnection), ok.ConnectionId, AuditSettings.OpsPrefix + "CreateConnection",
                    JsonSerializer.Serialize(new { Operator = subject, body.RooftopId, Provider = provider, Channel = channel, Ownership = ownership }, AuditSettings.Json), ct);
                view = View(await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == ok.ConnectionId, ct)) with
                {
                    WebhookRouteKey = ok.WebhookRouteKey,
                };
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "CreateConnection", view.Id, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.RowVersion));
        return TypedResults.Created((string?)null, view);
    }

    private static async Task<IResult> PutSecretAsync(
        Guid tenantId, Guid connectionId, OpsPutConnectionSecretRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, ProviderConnectionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.Credentials is null)
            return SettingsEndpoints.Invalid("credentials", "Required.");
        if (!IfMatch.TryRead(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        ConnectionWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            // Plan 5 Task 7: a dealer-owned connection's keys are verified with the provider first, with no transaction open (the service opens
            // its own short one after the provider answered, and runs the Ops: audit inside it). A refusal is committed too (LastError, audited)
            // and answered 400/409 with the reason code only.
            var ownership = await db.Set<ProviderConnection>().AsNoTracking().Where(c => c.Id == connectionId)
                .Select(c => (ConnectionOwnership?)c.Ownership).SingleOrDefaultAsync(ct);
            if (ownership == ConnectionOwnership.Dealer)
            {
                using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
                {
                    result = await service.PutDealerSecretAsync(db, connectionId, body.Credentials, subject, ifMatch, (outcome, token) => outcome switch
                    {
                        ConnectionWriteResult.Ok ok => db.AuditActionAsync(nameof(ProviderConnection), connectionId, AuditSettings.OpsPrefix + "PutConnectionSecret",
                            JsonSerializer.Serialize(new { Operator = subject, Version = ok.SecretVersion, Hint = ok.SecretHint }, AuditSettings.Json), token),
                        _ => db.AuditActionAsync(nameof(ProviderConnection), connectionId, AuditSettings.OpsPrefix + "PutConnectionSecretRefused",
                            JsonSerializer.Serialize(new { Operator = subject, Outcome = RefusalCode(outcome) }, AuditSettings.Json), token),
                    }, ct);
                }

                if (result is ConnectionWriteResult.Ok)
                    LogChanged(Logger(loggers), subject, "PutConnectionSecret", connectionId, tenantId);
                else if (RefusalCode(result) is { } code)
                {
                    LogRefused(Logger(loggers), subject, connectionId, tenantId, code);
                    // Fix round 1 (review M5): a refusal committed LastError (a new row version): its ETag lets staff retry with corrected keys.
                    if (await db.Set<ProviderConnection>().AsNoTracking().Where(c => c.Id == connectionId).Select(c => c.RowVersion).SingleOrDefaultAsync(ct) is { } current)
                        IfMatch.SetETag(context.Response, current);
                }
                return Respond(result, context.Response);
            }

            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await db.Database.UseTransactionAsync(tx, ct);

            // The entity row records the version and hint change (tier Operator); the Ops: row names the operator. Never the secret.
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
            {
                result = await service.PutSecretAsync(db, tenantId, connectionId, body.Credentials, subject, ifMatch, ct);
                if (result is not ConnectionWriteResult.Ok ok)
                    return Respond(result, context.Response);
                await db.AuditActionAsync(nameof(ProviderConnection), connectionId, AuditSettings.OpsPrefix + "PutConnectionSecret",
                    JsonSerializer.Serialize(new { Operator = subject, Version = ok.SecretVersion, Hint = ok.SecretHint }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "PutConnectionSecret", connectionId, tenantId);
        return Respond(result, context.Response);
    }

    private static async Task<IResult> SetStatusAsync(
        Guid tenantId, Guid connectionId, OpsSetConnectionStatusRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, ProviderConnectionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!TryParse<ProviderConnectionStatus>(body.Status, out var status))
            return SettingsEndpoints.Invalid("status", "Must be Active or Disabled.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required for a status change.");
        if (body.Reason.Trim().Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        if (!IfMatch.TryRead(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        ConnectionWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
            {
                result = await service.SetStatusAsync(db, connectionId, status, ifMatch, ct);
                if (result is not ConnectionWriteResult.Ok)
                    return Respond(result, context.Response);
                await db.AuditActionAsync(nameof(ProviderConnection), connectionId, AuditSettings.OpsPrefix + "SetConnectionStatus",
                    JsonSerializer.Serialize(new { Operator = subject, Status = status }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "SetConnectionStatus", connectionId, tenantId);
        return Respond(result, context.Response);
    }

    private static async Task<IResult> SetProviderHandlesStopReplyAsync(
        Guid tenantId, Guid connectionId, OpsSetProviderHandlesStopReplyRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, ProviderConnectionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.ProviderHandlesStopReply is not { } value)
            return SettingsEndpoints.Invalid(ProviderConnectionService.ProviderHandlesStopReplyKey, "Required: true or false.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required for a change of this setting.");
        var reason = body.Reason.Trim();
        if (reason.Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        if (!IfMatch.TryRead(context.Request, out var ifMatch, out var problem))
            return problem!;

        var subject = OpsEndpoints.Subject(context);
        ConnectionWriteResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            // The entity row records the config change (tier Operator, the reason); the service adds the Ops: row naming the operator.
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
            {
                result = await service.SetProviderHandlesStopReplyAsync(db, connectionId, value, reason, ifMatch, subject, ct);
                if (result is not ConnectionWriteResult.Ok)
                    return Respond(result, context.Response);
            }
            await tx.CommitAsync(ct);
        }

        // The setting already had that value: nothing was written (the row version is the one the caller sent), so nothing is logged.
        if (!((ConnectionWriteResult.Ok)result).RowVersion.AsSpan().SequenceEqual(ifMatch))
            LogChanged(Logger(loggers), subject, "SetProviderHandlesStopReply", connectionId, tenantId);
        return Respond(result, context.Response);
    }

    /// <summary>An enum member by name, any case; numbers are refused (a JSON client sends names).</summary>
    private static bool TryParse<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        result = default;
        var name = Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        return name is not null && Enum.TryParse(name, out result);
    }

    private static ConnectionView View(ProviderConnection c)
    {
        // Final fix wave (T13): the parsed document is disposed (its pooled buffers returned); the view keeps a clone.
        using var config = JsonDocument.Parse(c.ConfigJson);
        return new(c.Id, c.RooftopId, c.Provider.ToString(), c.Channel.ToString(), c.Ownership.ToString(), config.RootElement.Clone(),
            c.Status.ToString(), c.LastVerifiedAt, c.LastError, c.SecretVersion, c.SecretHint, c.SecretSetAt, c.SecretSetBy, c.CreatedAt,
            Convert.ToBase64String(c.RowVersion), ProviderConnectionService.ProviderHandlesStopReplyOf(c));
    }

    /// <summary>The HTTP answer for a <see cref="ConnectionWriteResult"/>; on success 204 with the connection's new ETag.</summary>
    private static IResult Respond(ConnectionWriteResult result, HttpResponse response)
    {
        switch (result)
        {
            case ConnectionWriteResult.Ok ok:
                IfMatch.SetETag(response, ok.RowVersion);
                return TypedResults.NoContent();
            case ConnectionWriteResult.Invalid invalid:
                return SettingsEndpoints.Invalid(invalid.Field, invalid.Message);
            case ConnectionWriteResult.NotFound:
                return OpsSettingsEndpoints.TenantNotFound();
            case ConnectionWriteResult.RooftopNotFound:
                return SettingsEndpoints.RooftopNotFound();
            case ConnectionWriteResult.PreconditionFailed:
                return IfMatch.Stale();
            case ConnectionWriteResult.Conflict conflict when IsReasonCode(conflict.Message):
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, ConflictTitle(conflict.Message), conflict.Message,
                    new Dictionary<string, object?> { ["reasonCode"] = conflict.Message });
            case ConnectionWriteResult.Conflict conflict:
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, conflict.Message);
            default:
                throw new InvalidOperationException($"Unhandled connection result {result.GetType().Name}.");
        }
    }

    /// <summary>A short code (lower-case letters, digits and hyphens), as the service's reason codes are; never provider text.</summary>
    private static bool IsReasonCode(string message) =>
        message.Length is > 0 and <= 64 && message.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    private static string ConflictTitle(string code) => code switch
    {
        ProviderConnectionService.AccountModeMismatch => "The connection's ownership does not match the channel's account mode.",
        ProviderConnectionService.AccountChanged => "The keys belong to another provider account than the connection's.",
        ProviderConnectionService.NotDealerOwned => "The connection is not dealer-owned.",
        ProviderConnectionService.DealerOwnedNeedsVerification => "A dealer-owned connection's keys are stored only once verified.",
        ProviderConnectionService.ConnectionDisabled => "The connection is disabled.",
        _ => "The connection's state does not allow this.",
    };

    /// <summary>The reason code of a refused dealer secret write (a verification refusal or a reason-code conflict), else null.</summary>
    private static string? RefusalCode(ConnectionWriteResult result) => result switch
    {
        ConnectionWriteResult.Invalid { Field: "credentials" } invalid when IsReasonCode(invalid.Message) => invalid.Message,
        ConnectionWriteResult.Conflict conflict when IsReasonCode(conflict.Message) => conflict.Message,
        _ => null,
    };

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsConnectionEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} did {Action} on connection {ConnectionId} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string action, Guid connectionId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} set keys on connection {ConnectionId} of tenant {TenantId}: refused ({ReasonCode})")]
    private static partial void LogRefused(ILogger logger, string operatorId, Guid connectionId, Guid tenantId, string reasonCode);
}
