using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// The provider connections of the dealer administration API (Plan 5 Task 10).
/// <list type="bullet">
/// <item><c>GET /api/admin/connections</c>: <c>[{id, channel, provider, rooftopId, ownership, status, secretHint, secretSetAt, secretSetBy,
/// lastVerifiedAt, lastErrorCode, rowVersion, providerHandlesStopReply}]</c>. <c>providerHandlesStopReply</c> (Plan 6 Task 2): for every Twilio
/// connection, dealer-owned or managed, whether the provider answers STOP itself (a setting, not a secret: true or false); null for SendGrid. A dealer-owned connection (<c>ownership</c> <c>Dealer</c>) shows its secret's hint (last 4),
/// when it was set and by whom (the user's display name, or <see cref="AdminEndpoints.StaffActor"/>), when its keys were last verified, its last
/// error as a reason code only, and its <c>rowVersion</c> (the If-Match of the secret PUT). A platform-managed connection (<c>ownership</c>
/// <c>Managed</c>) shows only that it exists, its channel, provider, rooftop, status and (Twilio) <c>providerHandlesStopReply</c>: every other
/// field is null (the dealer never set its secret). Never a secret, its ciphertext or data key, the secret's version, or the connection's config (account and subaccount SIDs,
/// messaging service SIDs, subuser names, the verified account) or webhook route key.</item>
/// <item><c>PUT /api/admin/connections/{connectionId}/secret</c>, body <c>{credentials}</c> (Twilio: <c>twilioAuthToken</c> and an optional API key
/// pair; SendGrid: <c>sendGridApiKey</c>): the dealer enters the keys of their own provider account. Only a dealer-owned connection of the
/// caller's tenant; any other (managed, another tenant's, unknown) is 404, the same answer, so nothing reveals that it exists. If-Match
/// required (428 / 412). The keys are verified with the provider first (<see cref="ProviderConnectionService.PutDealerSecretAsync(PlatformDbContext, Guid, ProviderCredentials, string, byte[], Func{ConnectionWriteResult, CancellationToken, Task}, CancellationToken)"/>);
/// accepted: stored as a new secret version, <c>secretSetBy</c> the user's id, 204 with the new ETag; refused: nothing stored, 400 with the reason
/// code in <c>errors.credentials</c> (409 <c>account-changed</c> for keys of another account), and the connection's new ETag (the refusal is
/// recorded in its LastError) for a retry. Audited by the entity row (version and hint, as the user); the credentials are never echoed, logged
/// or audited. Never under impersonation: it does not carry <c>AllowImpersonatedWrite</c> (the middleware refuses it), and the handler returns
/// 403 when <see cref="RequestTenantContext.IsImpersonating"/> before reading anything.</item>
/// </list>
/// </summary>
public static partial class AdminEndpoints
{
    /// <summary>The <c>ownership</c> of a platform-managed connection in the dealer's view.</summary>
    public const string ManagedOwnership = "Managed";

    public sealed record ConnectionView(
        Guid Id, string Channel, string Provider, Guid? RooftopId, string Ownership, string Status, string? SecretHint, DateTime? SecretSetAt,
        string? SecretSetBy, DateTime? LastVerifiedAt, string? LastErrorCode, string? RowVersion, bool? ProviderHandlesStopReply);

    public sealed record PutSecretRequest(ProviderCredentials? Credentials);

    private static async Task<IResult> ConnectionsAsync(
        RequestTenantContext request, PlatformDbContext db, ProviderConnectionService service, CancellationToken ct)
    {
        var tenantId = TenantOf(request);
        var rows = (await service.ListAsync(db, ct)).Where(c => c.TenantId == tenantId).ToList();
        // Who set a dealer-owned secret: a user of this tenant by name; anyone else (an operator's account id, a job) is staff.
        var setters = rows.Where(c => c.Ownership == ConnectionOwnership.Dealer)
            .Select(c => Guid.TryParse(c.SecretSetBy, out var id) ? id : (Guid?)null).OfType<Guid>().Distinct().ToList();
        var names = await db.Set<User>().AsNoTracking()
            .Where(u => u.TenantId == tenantId && setters.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        return TypedResults.Ok(rows.Select(c => ProjectConnection(c, names)).ToList());
    }

    /// <summary>A connection as a dealer sees it (see the type remarks): the secret's hint, time and setter only for a dealer-owned connection.</summary>
    private static ConnectionView ProjectConnection(ProviderConnection c, IReadOnlyDictionary<Guid, string> names)
    {
        if (c.Ownership != ConnectionOwnership.Dealer)
            return new ConnectionView(c.Id, c.Channel.ToString(), c.Provider.ToString(), c.RooftopId, ManagedOwnership, c.Status.ToString(),
                null, null, null, null, null, null, ProviderConnectionService.ProviderHandlesStopReplyOf(c));
        string? setBy = c.SecretSetBy is null ? null
            : Guid.TryParse(c.SecretSetBy, out var id) && names.TryGetValue(id, out var name) ? name
            : StaffActor;
        return new ConnectionView(c.Id, c.Channel.ToString(), c.Provider.ToString(), c.RooftopId, c.Ownership.ToString(), c.Status.ToString(),
            c.SecretVersion > 0 ? c.SecretHint : null, Utc(c.SecretSetAt), setBy, Utc(c.LastVerifiedAt), DealerReasonCodes.Describe(c.LastError).Code,
            Convert.ToBase64String(c.RowVersion), ProviderConnectionService.ProviderHandlesStopReplyOf(c));
    }

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    /// <summary>
    /// The secret PUT (see the type remarks). Internal so a test can call it directly with an impersonating request: the 403 comes before any
    /// read, write, verification or encryption.
    /// </summary>
    internal static async Task<IResult> PutSecretAsync(
        Guid connectionId, PutSecretRequest body, HttpContext context, RequestTenantContext request, PlatformDbContext db,
        ProviderConnectionService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (request.IsImpersonating)
            return Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Staff cannot enter a dealer's provider keys.",
                "Only the dealer's own administrators enter their provider keys.");
        if (request.UserId is not { } userId)
            return TenantResolutionMiddleware.Denied();
        if (body?.Credentials is null)
            return SettingsEndpoints.Invalid("credentials", "Required.");
        if (!IfMatch.TryRead(context.Request, out var ifMatch, out var problem))
            return problem!;

        var tenantId = TenantOf(request);
        var ownership = await db.Set<ProviderConnection>().AsNoTracking()
            .Where(c => c.Id == connectionId && c.TenantId == tenantId)
            .Select(c => (ConnectionOwnership?)c.Ownership).SingleOrDefaultAsync(ct);
        if (ownership != ConnectionOwnership.Dealer)
            return ConnectionNotFound();

        // Verifies with the provider (no transaction open), then stores in its own short transaction; the request context's audit interceptor
        // records the entity change (version, hint, LastError) as this user. Nothing here sees or keeps the credentials afterwards.
        var result = await service.PutDealerSecretAsync(db, connectionId, body.Credentials, userId.ToString("D"), ifMatch, null, ct);
        var logger = loggers.CreateLogger(typeof(AdminEndpoints).FullName!);
        if (result is ConnectionWriteResult.Ok ok)
        {
            LogKeysSet(logger, userId, connectionId);
            IfMatch.SetETag(context.Response, ok.RowVersion);
            return TypedResults.NoContent();
        }

        if (RefusalCode(result) is { } code)
        {
            LogKeysRefused(logger, userId, connectionId, code);
            // The refusal committed LastError (a new row version): its ETag lets the dealer retry with corrected keys.
            if (await db.Set<ProviderConnection>().AsNoTracking().Where(c => c.Id == connectionId).Select(c => c.RowVersion).SingleOrDefaultAsync(ct) is { } current)
                IfMatch.SetETag(context.Response, current);
        }
        return RespondToSecretWrite(result);
    }

    /// <summary>The HTTP answer for a refused dealer secret write (never the credentials; the reason code only).</summary>
    private static IResult RespondToSecretWrite(ConnectionWriteResult result) => result switch
    {
        ConnectionWriteResult.Invalid invalid => SettingsEndpoints.Invalid(invalid.Field, invalid.Message),
        ConnectionWriteResult.NotFound or ConnectionWriteResult.RooftopNotFound => ConnectionNotFound(),
        ConnectionWriteResult.Conflict { Message: ProviderConnectionService.NotDealerOwned } => ConnectionNotFound(),
        ConnectionWriteResult.PreconditionFailed => IfMatch.Stale(),
        ConnectionWriteResult.Conflict conflict when DealerReasonCodes.IsReasonCode(conflict.Message) =>
            Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, DealerReasonCodes.Describe(conflict.Message).Message!, null,
                new Dictionary<string, object?> { ["reasonCode"] = conflict.Message }),
        ConnectionWriteResult.Conflict conflict => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, conflict.Message),
        _ => throw new InvalidOperationException($"Unhandled connection result {result.GetType().Name}."),
    };

    /// <summary>The reason code of a refused write (a verification refusal or a reason-code conflict), else null.</summary>
    private static string? RefusalCode(ConnectionWriteResult result) => result switch
    {
        ConnectionWriteResult.Invalid { Field: "credentials" } invalid when DealerReasonCodes.IsReasonCode(invalid.Message) => invalid.Message,
        ConnectionWriteResult.Conflict conflict when DealerReasonCodes.IsReasonCode(conflict.Message) => conflict.Message,
        _ => null,
    };

    private static IResult ConnectionNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The connection was not found.");

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} set the provider keys of connection {ConnectionId}")]
    private static partial void LogKeysSet(ILogger logger, Guid userId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "User {UserId} entered provider keys for connection {ConnectionId}: refused ({ReasonCode})")]
    private static partial void LogKeysRefused(ILogger logger, Guid userId, Guid connectionId, string reasonCode);
}
