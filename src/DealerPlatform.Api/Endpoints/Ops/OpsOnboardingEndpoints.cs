using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Onboarding;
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
/// <c>/ops/tenants/{tenantId}/onboarding</c>: the messaging onboarding state machine (Plan 4 Task 10, spec 7.7). Same conventions as
/// <see cref="OpsConnectionEndpoints"/>: a full operator session, the platform login with the tenant pinned, impersonation refused (403), every
/// write audited with tier Operator in the same transaction as the change, plus an <c>Ops:</c> row naming the operator. Writes go through
/// <see cref="OnboardingService"/>.
/// <list type="bullet">
/// <item><c>GET</c>: every track with its units and steps (unwritten steps NotStarted). <c>business-profile</c> steps carry <c>hasProfile</c>
/// and <c>profileRowVersion</c> (the profile's ETag), never the profile. Unknown tenant: 404.</item>
/// <item><c>PUT /business-profile</c>, body <c>{rooftopId?, legalName, ein, address{street, city, state, postalCode}, contact{firstName, lastName,
/// email, phone}, website?}</c>: creates or replaces the brand unit's profile (a rooftopId makes that rooftop a separate-EIN brand unit).
/// If-Match required once a profile exists (428 / 412). 200 with the profile's ETag. 400 never echoes a value; nothing here logs or audits the
/// EIN or contact.</item>
/// <item><c>POST /{track}/{step}</c>, body <c>{rooftopId?, status, providerRef?, note?, reason}</c>: an operator sets a step (manual steps such as
/// <c>carrier-optout</c>, or a correction). Track by name (<c>SmsBrand</c> or <c>sms-brand</c>, any case). Status: InProgress,
/// WaitingOnProvider, ActionRequired, Done or Failed; Done needs every earlier step Done (409 <c>onboarding-out-of-order</c>). Reason required
/// (on the audit rows); <c>note</c> goes only into the <c>Ops:</c> audit row. If-Match required once the step has a row (its first write has
/// none to name). 200 with the step and its ETag. The step's LastError is cleared: an operator's change supersedes the provider's last error.
/// <c>SmsBrand/business-profile</c> Done needs the unit's stored profile (409 <c>onboarding-profile-missing</c>).</item>
/// <item><c>POST /sms-brand/{rooftopId}/revert</c>, body <c>{reason}</c>: undoes a rooftop brand unit (deletes its SmsBrand step rows and its
/// business profile; the rooftop is back on the group's brand unit). 409 <c>onboarding-brand-registered</c> once its <c>brand</c> step is Done;
/// 404 for a rooftop outside the tenant. Audited <c>Ops:RevertBrandUnit</c> (with the reason) plus the entity deletes. 204, also when there was
/// nothing to delete.</item>
/// </list>
/// </summary>
public static partial class OpsOnboardingEndpoints
{
    public const int MaxNoteLength = 500;

    public sealed record OpsRevertBrandUnitRequest(string? Reason);

    public sealed record OpsSetStepRequest(Guid? RooftopId, string? Status, string? ProviderRef, string? Note, string? Reason);

    public sealed record OpsPutBusinessProfileRequest(
        Guid? RooftopId, string? LegalName, string? Ein, BusinessAddressInput? Address, BusinessContactInput? Contact, string? Website);

    public sealed record StepView(
        string Step, string Status, Guid? Id, string? ProviderRef, string? LastError, DateTime? UpdatedAt, string? UpdatedBy, string? RowVersion,
        bool? HasProfile, string? ProfileRowVersion);

    public sealed record UnitView(Guid? RooftopId, IReadOnlyList<StepView> Steps);

    public sealed record TrackView(string Track, IReadOnlyList<UnitView> Units);

    public sealed record OverviewView(IReadOnlyList<TrackView> Tracks);

    public sealed record StepWriteView(
        Guid Id, string Track, Guid? RooftopId, string Step, string Status, string? ProviderRef, string? LastError, DateTime UpdatedAt, string UpdatedBy,
        string RowVersion);

    public sealed record ProfileWriteView(Guid? RooftopId, bool HasProfile, string RowVersion);

    public static IEndpointRouteBuilder MapOpsOnboardingEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/onboarding", "Onboarding");
        group.MapGet("", GetAsync);
        group.MapPut("/business-profile", PutProfileAsync);
        group.MapPost("/{track}/{step}", SetStepAsync);
        group.MapPost("/sms-brand/{rooftopId:guid}/revert", RevertBrandUnitAsync);
        return app;
    }

    private static async Task<IResult> GetAsync(
        Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, OnboardingService service, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();

        var tracks = await service.GetOverviewAsync(db, ct);
        return TypedResults.Ok(new OverviewView(tracks.Select(t => new TrackView(t.Track.ToString(), t.Units.Select(u => new UnitView(u.RooftopId,
            u.Steps.Select(s => new StepView(s.Step, s.Status.ToString(), s.Id, s.ProviderRef, s.LastError, s.UpdatedAt, s.UpdatedBy, Base64(s.RowVersion),
                s.HasProfile, Base64(s.ProfileRowVersion))).ToList())).ToList())).ToList()));
    }

    private static async Task<IResult> PutProfileAsync(
        Guid tenantId, OpsPutBusinessProfileRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        OnboardingService service, ILoggerFactory loggers, CancellationToken ct)
    {
        // Validated before any database work; the messages name the field only.
        var input = new BusinessProfileInput(body.LegalName, body.Ein, body.Address, body.Contact, body.Website);
        var (errors, _) = OnboardingService.ValidateProfile(input);
        if (errors.Count > 0)
            return Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
                "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });
        var precondition = ReadPrecondition(context.Request, out var badIfMatch);
        if (badIfMatch)
            return IfMatch.Stale();

        var subject = OpsEndpoints.Subject(context);
        OnboardingWriteResult.Ok ok;
        Guid stepId;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
            {
                var result = await service.PutProfileAsync(db, tenantId, body.RooftopId, input, subject, precondition, ct);
                if (result is not OnboardingWriteResult.Ok written)
                    return Respond(result);
                ok = written;
                stepId = await db.Set<MessagingBusinessProfile>().Where(p => p.Id == ok.RowId).Select(p => p.OnboardingId).SingleAsync(ct);
                // Names the unit and the operator, never a profile value.
                await db.AuditActionAsync(nameof(MessagingBusinessProfile), ok.RowId, AuditSettings.OpsPrefix + "PutBusinessProfile",
                    JsonSerializer.Serialize(new { Operator = subject, body.RooftopId, OnboardingId = stepId }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "PutBusinessProfile", stepId, tenantId);
        IfMatch.SetETag(context.Response, ok.RowVersion);
        return TypedResults.Ok(new ProfileWriteView(body.RooftopId, true, Convert.ToBase64String(ok.RowVersion)));
    }

    private static async Task<IResult> SetStepAsync(
        Guid tenantId, string track, string step, OpsSetStepRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, OnboardingService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (!TryParseTrack(track, out var parsedTrack))
            return SettingsEndpoints.Invalid("track", $"Must be one of: {string.Join(", ", Enum.GetNames<OnboardingTrack>())}.");
        if (OnboardingSteps.IndexOf(parsedTrack, step) < 0)
            return SettingsEndpoints.Invalid("step", $"Must be one of: {string.Join(", ", OnboardingSteps.For(parsedTrack))}.");
        if (!TryParse<OnboardingStepStatus>(body.Status, out var status) || status == OnboardingStepStatus.NotStarted)
            return SettingsEndpoints.Invalid("status", "Must be InProgress, WaitingOnProvider, ActionRequired, Done or Failed.");
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required for a step change.");
        if (body.Reason.Trim().Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        var note = string.IsNullOrWhiteSpace(body.Note) ? null : body.Note.Trim();
        if (note is { Length: > MaxNoteLength })
            return SettingsEndpoints.Invalid("note", $"At most {MaxNoteLength} characters.");
        var precondition = ReadPrecondition(context.Request, out var badIfMatch);
        if (badIfMatch)
            return IfMatch.Stale();

        var subject = OpsEndpoints.Subject(context);
        StepWriteView view;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
            {
                var result = await service.SetAsync(db, tenantId, parsedTrack, body.RooftopId, step, status, body.ProviderRef, null, subject, precondition, ct);
                if (result is not OnboardingWriteResult.Ok ok)
                    return Respond(result);
                await db.AuditActionAsync(nameof(MessagingOnboarding), ok.RowId, AuditSettings.OpsPrefix + "SetOnboardingStep",
                    JsonSerializer.Serialize(new { Operator = subject, Track = parsedTrack, Step = step, body.RooftopId, Status = status, body.ProviderRef, Note = note },
                        AuditSettings.Json), ct);
                view = View(await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Id == ok.RowId, ct));
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "SetOnboardingStep", view.Id, tenantId);
        IfMatch.SetETag(context.Response, Convert.FromBase64String(view.RowVersion));
        return TypedResults.Ok(view);
    }

    private static async Task<IResult> RevertBrandUnitAsync(
        Guid tenantId, Guid rooftopId, OpsRevertBrandUnitRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, OnboardingService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required to revert a brand unit.");
        if (body.Reason.Trim().Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");

        var subject = OpsEndpoints.Subject(context);
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
            {
                var result = await service.RevertBrandUnitAsync(db, tenantId, rooftopId, ct);
                if (result is not OnboardingWriteResult.Reverted reverted)
                    return Respond(result);
                // The entity id is the rooftop (the unit); the row names the deleted steps, never a profile value.
                await db.AuditActionAsync(nameof(MessagingOnboarding), rooftopId, AuditSettings.OpsPrefix + "RevertBrandUnit",
                    JsonSerializer.Serialize(new { Operator = subject, RooftopId = rooftopId, reverted.Steps, reverted.HadProfile }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        LogReverted(Logger(loggers), subject, rooftopId, tenantId);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The client's If-Match as a precondition: none sent is a precondition with no version (fine for a row that does not exist yet, 428 for one
    /// that does); a malformed value sets <paramref name="malformed"/> (412).
    /// </summary>
    private static OnboardingPrecondition ReadPrecondition(HttpRequest request, out bool malformed)
    {
        malformed = false;
        if (request.Headers.IfMatch.Count == 0 || request.Headers.IfMatch.All(string.IsNullOrWhiteSpace))
            return new OnboardingPrecondition(null);
        if (IfMatch.TryRead(request, out var version, out _))
            return new OnboardingPrecondition(version);
        malformed = true;
        return new OnboardingPrecondition(null);
    }

    /// <summary>A track by enum name or kebab case (<c>SmsBrand</c>, <c>sms-brand</c>), any case; numbers are refused.</summary>
    private static bool TryParseTrack(string? value, out OnboardingTrack track) =>
        TryParse(value?.Replace("-", "", StringComparison.Ordinal), out track);

    private static bool TryParse<TEnum>(string? value, out TEnum result) where TEnum : struct, Enum
    {
        result = default;
        var name = Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, value?.Trim(), StringComparison.OrdinalIgnoreCase));
        return name is not null && Enum.TryParse(name, out result);
    }

    private static string? Base64(byte[]? value) => value is null ? null : Convert.ToBase64String(value);

    private static StepWriteView View(MessagingOnboarding o) =>
        new(o.Id, o.Track.ToString(), o.RooftopId, o.Step, o.Status.ToString(), o.ProviderRef, o.LastError, o.UpdatedAt, o.UpdatedByName,
            Convert.ToBase64String(o.RowVersion));

    private static IResult Respond(OnboardingWriteResult result) => result switch
    {
        OnboardingWriteResult.Invalid invalid => SettingsEndpoints.Invalid(invalid.Field, invalid.Message),
        OnboardingWriteResult.RooftopNotFound => SettingsEndpoints.RooftopNotFound(),
        OnboardingWriteResult.PreconditionRequired => Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
            "This update needs an If-Match header.", "Send the ETag from your last read of this resource as If-Match."),
        OnboardingWriteResult.PreconditionFailed => IfMatch.Stale(),
        OnboardingWriteResult.OutOfOrder outOfOrder => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingOutOfOrder,
            "An earlier onboarding step is not done.", $"Finish \"{outOfOrder.BlockingStep}\" first.",
            new Dictionary<string, object?> { ["blockingStep"] = outOfOrder.BlockingStep }),
        OnboardingWriteResult.ProfileMissing => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingProfileMissing,
            "The brand unit has no business profile.", "Store the business profile (PUT .../onboarding/business-profile) first."),
        OnboardingWriteResult.BrandRegistered => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingBrandRegistered,
            "The rooftop's brand is registered.", "A rooftop brand unit can be reverted only before its brand step is done."),
        _ => throw new InvalidOperationException($"Unhandled onboarding result {result.GetType().Name}."),
    };

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsOnboardingEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} did {Action} on onboarding step {StepId} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string action, Guid stepId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} reverted the brand unit of rooftop {RooftopId} of tenant {TenantId}")]
    private static partial void LogReverted(ILogger logger, string operatorId, Guid rooftopId, Guid tenantId);
}
