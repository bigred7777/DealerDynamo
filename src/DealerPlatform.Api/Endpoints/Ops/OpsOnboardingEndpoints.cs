using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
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
/// Final fix wave (F5): only the manual steps (<c>SmsBrand/carrier-optout</c>, <c>SmsRooftop/live</c>, <c>EmailGroup/live</c>;
/// <see cref="OnboardingSteps.IsProvisioned"/>) may be set to any status here; a step a provisioning action owns may only be corrected to
/// InProgress or ActionRequired (409 <c>onboarding-step-provisioned</c> otherwise) and takes no <c>providerRef</c> (400). Plan 5 Task 9: a
/// dealer-owned email channel sends only from the dealer's own domain, so <c>EmailGroup/live</c> Done is refused (409 <c>provisioning-failed</c>,
/// <c>reasonCode</c> <c>own-domain-required</c>) until an own-domain track (the group's or a rooftop's) is wholly Done.</item>
/// <item><c>POST /sms-brand/{rooftopId}/revert</c>, body <c>{reason}</c>: undoes a rooftop brand unit (deletes its SmsBrand step rows and its
/// business profile; the rooftop is back on the group's brand unit). 409 <c>onboarding-brand-registered</c> once its <c>brand</c> step is Done;
/// Plan 4 Task 12: 409 <c>onboarding-brand-submitted</c> (extension <c>reasonCode</c>: <c>brand-in-progress</c> or <c>provider-objects-exist</c>)
/// while its brand step is InProgress or WaitingOnProvider or any of its rows has a ProviderRef; If-Match (the unit's business-profile step, else
/// its first row) required once the unit has rows (428 / 412). 404 for a rooftop outside the tenant. Audited <c>Ops:RevertBrandUnit</c> (with
/// the reason) plus the entity deletes. 204, also when there was nothing to delete (then nothing is audited).</item>
/// <item>Plan 4 Task 14: <c>PUT /sms/campaign/throughput</c>, body <c>{rooftopId?, throughputPerMinute, reason?}</c>: the brand unit's campaign
/// throughput (1 to 6000 per minute), which paces SMS campaigns; If-Match on the campaign step (428 / 412); 409 <c>onboarding-out-of-order</c>
/// before the unit has a campaign step. The GET shows it as <c>throughputPerMinute</c> on <c>SmsBrand/campaign</c> steps.</item>
/// <item>Plan 4 Task 12, Twilio provisioning (<see cref="TwilioProvisioning"/>), each <c>POST /sms/{action}</c>, serialised per tenant (409
/// <c>provisioning-failed</c> / <c>provisioning-busy</c> while another runs), 503 <c>twilio-parent-not-configured</c> while the parent account's
/// settings are missing. 200 with what the action did (<see cref="ProvisioningView"/>: the step as stored and the ids created) or a problem:
/// 400 (field), 404 (rooftop), 409 <c>onboarding-out-of-order</c> (with <c>blockingStep</c>) or <c>provisioning-failed</c> (with
/// <c>reasonCode</c>), 422 (Twilio refused; <c>reasonCode</c> <c>twilio-{code}</c>), 502 (<c>provider-outcome-unknown</c>: the step stays
/// InProgress and the next call looks the object up before creating anything; <c>twilio-auth-failed</c>), 503 (<c>provider-unavailable</c>).
/// Actions are idempotent commands, so If-Match is not required on them; <c>business-profile</c> with a profile body replaces the stored profile
/// and needs If-Match on it once one exists, as the PUT does.
/// <list type="bullet">
/// <item><c>subaccount</c> <c>{rooftopId?}</c>: the group's subaccount (or a rooftop's own, with <c>sms.separateSubaccount</c>) and its Active
/// Twilio connection, the subaccount token stored as its secret.</item>
/// <item><c>business-profile</c> <c>{rooftopId?, legalName?, ein?, address?, contact?, website?, businessType?}</c>: stores the profile (when
/// given) and submits the Trust Hub secondary customer profile.</item>
/// <item><c>brand</c> <c>{rooftopId?, companyType?, stockExchange?, stockTicker?}</c>; <c>campaign</c> <c>{rooftopId?, useCase,
/// sampleMessages[], optInDescription?}</c> (the pre-fill is <c>GET /sms/campaign-text?rooftopId=</c>); <c>messaging-service</c>
/// <c>{rooftopId?}</c>; <c>number</c> <c>{rooftopId, areaCode?}</c>; <c>test-send</c> <c>{rooftopId, to}</c> (returns the message id).</item>
/// </list></item>
/// <item>Plan 4 Task 13, SendGrid provisioning (<see cref="SendGridProvisioning"/>), each <c>POST /email/{action}</c>, with the same
/// conventions and problem mapping (503 <c>sendgrid-parent-not-configured</c>, <c>sendgrid-ips-not-configured</c>,
/// <c>email-domain-not-configured</c>, <c>dns-not-configured</c>, <c>dns-zone-mismatch</c> while a platform setting is missing):
/// <list type="bullet">
/// <item><c>subuser</c> <c>{}</c>: the group's subuser, its <c>mail.send</c> API key (stored as the secret of the group's Active SendGrid
/// connection, never returned).</item>
/// <item><c>subdomain</c> <c>{}</c>: <c>{tenantSlug}.{Email:SharedParentDomain}</c> authenticated, its CNAMEs written to the Azure DNS zone,
/// the signed event webhook configured, the rooftops' From addresses set; Done or WaitingOnProvider (validation).</item>
/// <item><c>test-send</c> <c>{rooftopId, to}</c>: a Transactional test email (returns the message id).</item>
/// <item><c>own-domain</c> <c>{rooftopId?, domain}</c>: authenticates the dealer's own domain; returns <c>dnsRecords</c> for the dealer to
/// publish (nothing is written to the platform zone). <c>own-domain/verify</c> <c>{rooftopId?}</c>: validates it and moves the From
/// address(es) to it. Staff console Task 15: <c>GET own-domain?rooftopId=</c> reads the unit's domain and its records (each with SendGrid's
/// <c>valid</c>) again, read only.</item>
/// </list></item>
/// </list>
/// </summary>
public static partial class OpsOnboardingEndpoints
{
    public const int MaxNoteLength = 500;

    /// <summary>F5: the problem slug (and reason code) of a generic step write refused because a provisioning action owns the step.</summary>
    public const string StepProvisionedSlug = "onboarding-step-provisioned";

    public sealed record OpsRevertBrandUnitRequest(string? Reason);

    public sealed record OpsUnitRequest(Guid? RooftopId);

    public sealed record OpsProvisionProfileRequest(
        Guid? RooftopId, string? LegalName, string? Ein, BusinessAddressInput? Address, BusinessContactInput? Contact, string? Website, string? BusinessType);

    public sealed record OpsBrandRequest(Guid? RooftopId, string? CompanyType, string? StockExchange, string? StockTicker);

    public sealed record OpsCampaignRequest(Guid? RooftopId, string? UseCase, IReadOnlyList<string>? SampleMessages, string? OptInDescription);

    public sealed record OpsNumberRequest(Guid? RooftopId, string? AreaCode);

    public sealed record OpsTestSendRequest(Guid? RooftopId, string? To);

    public sealed record CampaignTextView(Guid? RooftopId, string OptInDescription);

    public sealed record OpsOwnDomainRequest(Guid? RooftopId, string? Domain);

    /// <summary>Plan 4 Task 14: <c>PUT /sms/campaign/throughput</c>. <c>reason</c> is optional and goes on the audit rows when given.</summary>
    public sealed record OpsCampaignThroughputRequest(Guid? RooftopId, int? ThroughputPerMinute, string? Reason);

    public sealed record CampaignThroughputView(Guid Id, Guid? RooftopId, int ThroughputPerMinute, string RowVersion);

    /// <summary>Twilio's business types for a customer profile's business information.</summary>
    public static readonly IReadOnlyList<string> BusinessTypes =
        ["Limited Liability Corporation", "Corporation", "Partnership", "Sole Proprietorship", "Co-operative", "Non-profit Corporation"];

    public sealed record OpsSetStepRequest(Guid? RooftopId, string? Status, string? ProviderRef, string? Note, string? Reason);

    public sealed record OpsPutBusinessProfileRequest(
        Guid? RooftopId, string? LegalName, string? Ein, BusinessAddressInput? Address, BusinessContactInput? Contact, string? Website);

    public sealed record StepView(
        string Step, string Status, Guid? Id, string? ProviderRef, string? LastError, DateTime? UpdatedAt, string? UpdatedBy, string? RowVersion,
        bool? HasProfile, string? ProfileRowVersion, int? ThroughputPerMinute = null, bool Adopted = false);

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
        group.MapGet("", GetAsync).WithName("getOnboarding").Produces<OverviewView>();
        group.MapPut("/business-profile", PutProfileAsync).WithName("putBusinessProfile").Produces<ProfileWriteView>()
            .WithIfMatch(IfMatchUse.Optional).WithETag(StatusCodes.Status200OK);
        group.MapPost("/{track}/{step}", SetStepAsync).WithName("setOnboardingStep").Produces<StepWriteView>()
            .WithIfMatch(IfMatchUse.Optional).WithETag(StatusCodes.Status200OK);
        group.MapPost("/sms-brand/{rooftopId:guid}/revert", RevertBrandUnitAsync).WithName("revertBrandUnit").Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Optional);
        // Plan 4 Task 12: Twilio provisioning (literal segments win over /{track}/{step}).
        group.MapPost("/sms/subaccount", (Guid tenantId, OpsUnitRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "subaccount", context, connections, request, loggers,
                (db, actor) => provisioning.SubaccountAsync(db, tenantId, body.RooftopId, actor, ct), ct))
            .WithName("provisionSmsSubaccount").Produces<ProvisioningView>();
        group.MapPost("/sms/business-profile", ProvisionProfileAsync).WithName("provisionSmsBusinessProfile").Produces<ProvisioningView>()
            .WithIfMatch(IfMatchUse.Optional);
        group.MapPost("/sms/brand", (Guid tenantId, OpsBrandRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "brand", context, connections, request, loggers,
                (db, actor) => provisioning.BrandAsync(db, tenantId, body.RooftopId, new BrandInput(body.CompanyType, body.StockExchange, body.StockTicker), actor, ct), ct))
            .WithName("provisionSmsBrand").Produces<ProvisioningView>();
        group.MapGet("/sms/campaign-text", CampaignTextAsync).WithName("getCampaignText").Produces<CampaignTextView>();
        group.MapPut("/sms/campaign/throughput", SetCampaignThroughputAsync).WithName("setCampaignThroughput").Produces<CampaignThroughputView>()
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status200OK);
        group.MapPost("/sms/campaign", (Guid tenantId, OpsCampaignRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "campaign", context, connections, request, loggers,
                (db, actor) => provisioning.CampaignAsync(db, tenantId, body.RooftopId,
                    new CampaignInput(body.UseCase, body.SampleMessages, body.OptInDescription), actor, ct), ct))
            .WithName("provisionSmsCampaign").Produces<ProvisioningView>();
        group.MapPost("/sms/messaging-service", (Guid tenantId, OpsUnitRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "messaging-service", context, connections, request, loggers,
                (db, actor) => provisioning.MessagingServiceAsync(db, tenantId, body.RooftopId, actor, ct), ct))
            .WithName("provisionSmsMessagingService").Produces<ProvisioningView>();
        group.MapPost("/sms/number", (Guid tenantId, OpsNumberRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            body.RooftopId is not { } rooftopId || rooftopId == Guid.Empty
                ? Task.FromResult(SettingsEndpoints.Invalid("rooftopId", "Required."))
                : ProvisionAsync(tenantId, "number", context, connections, request, loggers,
                    (db, actor) => provisioning.NumberAsync(db, tenantId, rooftopId, body.AreaCode?.Trim(), actor, ct), ct))
            .WithName("provisionSmsNumber").Produces<ProvisioningView>();
        group.MapPost("/sms/test-send", (Guid tenantId, OpsTestSendRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            body.RooftopId is not { } rooftopId || rooftopId == Guid.Empty
                ? Task.FromResult(SettingsEndpoints.Invalid("rooftopId", "Required."))
                : ProvisionAsync(tenantId, "test-send", context, connections, request, loggers,
                    (db, actor) => provisioning.TestSendAsync(db, tenantId, rooftopId, body.To, actor, ct), ct))
            .WithName("sendSmsTest").Produces<ProvisioningView>();
        // Plan 4 Task 13: SendGrid provisioning.
        group.MapPost("/email/subuser", (Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
                SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "email-subuser", context, connections, request, loggers,
                (db, actor) => provisioning.SubuserAsync(db, tenantId, actor, ct), ct))
            .WithName("provisionEmailSubuser").Produces<ProvisioningView>();
        group.MapPost("/email/subdomain", (Guid tenantId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
                SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "email-subdomain", context, connections, request, loggers,
                (db, actor) => provisioning.SubdomainAsync(db, tenantId, actor, ct), ct))
            .WithName("provisionEmailSubdomain").Produces<ProvisioningView>();
        group.MapPost("/email/test-send", (Guid tenantId, OpsTestSendRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            body.RooftopId is not { } rooftopId || rooftopId == Guid.Empty
                ? Task.FromResult(SettingsEndpoints.Invalid("rooftopId", "Required."))
                : ProvisionAsync(tenantId, "email-test-send", context, connections, request, loggers,
                    (db, actor) => provisioning.TestSendAsync(db, tenantId, rooftopId, body.To, actor, ct), ct))
            .WithName("sendEmailTest").Produces<ProvisioningView>();
        group.MapPost("/email/own-domain", (Guid tenantId, OpsOwnDomainRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "email-own-domain", context, connections, request, loggers,
                (db, actor) => provisioning.OwnDomainAsync(db, tenantId, body.RooftopId, body.Domain, actor, ct), ct))
            .WithName("provisionEmailOwnDomain").Produces<ProvisioningView>();
        group.MapGet("/email/own-domain", OwnDomainRecordsAsync).WithName("getEmailOwnDomain").Produces<SendGridProvisioning.OwnDomainRecords>();
        group.MapPost("/email/own-domain/verify", (Guid tenantId, OpsUnitRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct) =>
            ProvisionAsync(tenantId, "email-own-domain-verify", context, connections, request, loggers,
                (db, actor) => provisioning.OwnDomainVerifyAsync(db, tenantId, body.RooftopId, actor, ct), ct))
            .WithName("verifyEmailOwnDomain").Produces<ProvisioningView>();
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
                s.HasProfile, Base64(s.ProfileRowVersion), s.ThroughputPerMinute, s.Adopted)).ToList())).ToList())).ToList()));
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
        RequestTenantContext request, OnboardingService service, SendGridProvisioning sendGrid, ILoggerFactory loggers, CancellationToken ct)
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
        // Final fix wave (F5): a step a provisioning action owns is never hand-set Done here (that would mark the channel live with nothing
        // provisioned behind it), and never given a ProviderRef; only a correction to InProgress or ActionRequired, with the reason.
        if (OnboardingSteps.IsProvisioned(parsedTrack, step))
        {
            if (body.ProviderRef is not null)
                return SettingsEndpoints.Invalid("providerRef", "Not accepted for a step a provisioning action sets.");
            if (status is not (OnboardingStepStatus.InProgress or OnboardingStepStatus.ActionRequired))
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ForSlug(StepProvisionedSlug), "The step is set by provisioning.",
                    $"Run its provisioning action instead; \"{step}\" may only be corrected to InProgress or ActionRequired here.",
                    new Dictionary<string, object?> { ["reasonCode"] = StepProvisionedSlug });
        }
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
            // Plan 5 Task 9: a dealer-owned email channel goes live only on a domain of the dealer's own (it has no shared-domain sender).
            if (parsedTrack == OnboardingTrack.EmailGroup && step == OnboardingSteps.Live && status == OnboardingStepStatus.Done
                && await sendGrid.DealerOwnedAsync(db, tenantId, ct) && !await SendGridProvisioning.OwnDomainLiveAsync(db, ct))
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ProvisioningFailed, "The group has no domain of its own live yet.",
                    "A dealer-owned email account sends only from the dealer's own domain: verify one (own-domain, then own-domain/verify) first.",
                    new Dictionary<string, object?> { ["reasonCode"] = SendGridProvisioning.OwnDomainRequired });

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

    /// <summary>
    /// Plan 4 Task 14: <c>PUT /sms/campaign/throughput</c>, body <c>{rooftopId?, throughputPerMinute, reason?}</c>: sets the brand unit's campaign
    /// throughput (null rooftop: the group's unit; a rooftop: that separate-EIN unit), which paces its SMS campaigns. 1 to 6000 (400 otherwise).
    /// If-Match on the unit's <c>SmsBrand/campaign</c> step row is required (428 / 412); 409 <c>onboarding-out-of-order</c> (blockingStep
    /// <c>campaign</c>) while the unit has no campaign step; 404 for a rooftop outside the tenant. Stored with <c>throughputSource: "operator"</c>,
    /// which Twilio's value (reconciler, provisioning) never replaces (fix round 1, M3). Audited with tier Operator (the entity update)
    /// plus <c>Ops:SetCampaignThroughput</c> naming the operator. 200 with the step's new ETag.
    /// </summary>
    private static async Task<IResult> SetCampaignThroughputAsync(
        Guid tenantId, OpsCampaignThroughputRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        OnboardingService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (body.ThroughputPerMinute is not { } perMinute || perMinute is < BrandThroughput.Min or > BrandThroughput.Max)
            return SettingsEndpoints.Invalid("throughputPerMinute", $"Must be a whole number from {BrandThroughput.Min} to {BrandThroughput.Max}.");
        var reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim();
        if (reason is { Length: > AuditActor.MaxReasonLength })
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        var precondition = ReadPrecondition(context.Request, out var badIfMatch);
        if (badIfMatch)
            return IfMatch.Stale();

        var subject = OpsEndpoints.Subject(context);
        OnboardingWriteResult.Ok ok;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), reason)))
            {
                var result = await service.SetCampaignThroughputAsync(db, tenantId, body.RooftopId, perMinute, BrandThroughput.SourceOperator, subject, precondition, ct);
                if (result is not OnboardingWriteResult.Ok written)
                    return Respond(result);
                ok = written;
                await db.AuditActionAsync(nameof(MessagingOnboarding), ok.RowId, AuditSettings.OpsPrefix + "SetCampaignThroughput",
                    JsonSerializer.Serialize(new { Operator = subject, body.RooftopId, ThroughputPerMinute = perMinute }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        LogChanged(Logger(loggers), subject, "SetCampaignThroughput", ok.RowId, tenantId);
        IfMatch.SetETag(context.Response, ok.RowVersion);
        return TypedResults.Ok(new CampaignThroughputView(ok.RowId, body.RooftopId, perMinute, Convert.ToBase64String(ok.RowVersion)));
    }

    private static async Task<IResult> RevertBrandUnitAsync(
        Guid tenantId, Guid rooftopId, OpsRevertBrandUnitRequest body, HttpContext context, ApiConnectionStrings connections,
        RequestTenantContext request, OnboardingService service, ILoggerFactory loggers, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Reason))
            return SettingsEndpoints.Invalid("reason", "Required to revert a brand unit.");
        if (body.Reason.Trim().Length > AuditActor.MaxReasonLength)
            return SettingsEndpoints.Invalid("reason", $"At most {AuditActor.MaxReasonLength} characters.");
        // Plan 4 Task 12 (carried requirement 4): If-Match on the unit's anchor row (its business-profile step) once the unit has rows.
        var precondition = ReadPrecondition(context.Request, out var badIfMatch);
        if (badIfMatch)
            return IfMatch.Stale();

        var subject = OpsEndpoints.Subject(context);
        var changed = false;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(ct);
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            await db.Database.UseTransactionAsync(tx, ct);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();

            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), body.Reason)))
            {
                var result = await service.RevertBrandUnitAsync(db, tenantId, rooftopId, precondition, ct);
                if (result is not OnboardingWriteResult.Reverted reverted)
                    return Respond(result);
                // The entity id is the rooftop (the unit); the row names the deleted steps, never a profile value. Nothing deleted (a no-op
                // revert): no Ops row, which would claim a revert that never happened.
                changed = reverted.Steps.Count > 0 || reverted.HadProfile;
                if (changed)
                    await db.AuditActionAsync(nameof(MessagingOnboarding), rooftopId, AuditSettings.OpsPrefix + "RevertBrandUnit",
                        JsonSerializer.Serialize(new { Operator = subject, RooftopId = rooftopId, reverted.Steps, reverted.HadProfile }, AuditSettings.Json), ct);
            }
            await tx.CommitAsync(ct);
        }

        if (changed)
            LogReverted(Logger(loggers), subject, rooftopId, tenantId);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> ProvisionProfileAsync(
        Guid tenantId, OpsProvisionProfileRequest body, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        TwilioProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct)
    {
        var businessType = string.IsNullOrWhiteSpace(body.BusinessType) ? BusinessTypes[0] : BusinessTypes.FirstOrDefault(t => t == body.BusinessType.Trim());
        if (businessType is null)
            return SettingsEndpoints.Invalid("businessType", $"Must be one of: {string.Join(", ", BusinessTypes)}.");
        BusinessProfileInput? input = null;
        if (body.LegalName is not null || body.Ein is not null || body.Address is not null || body.Contact is not null || body.Website is not null)
        {
            // Validated before any database work; the messages name the field only.
            input = new BusinessProfileInput(body.LegalName, body.Ein, body.Address, body.Contact, body.Website);
            var (errors, _) = OnboardingService.ValidateProfile(input);
            if (errors.Count > 0)
                return Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
                    "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });
        }
        var precondition = ReadPrecondition(context.Request, out var badIfMatch);
        if (badIfMatch)
            return IfMatch.Stale();
        return await ProvisionAsync(tenantId, "business-profile", context, connections, request, loggers,
            (db, actor) => provisioning.BusinessProfileAsync(db, tenantId, body.RooftopId, input, precondition, businessType, actor, ct), ct);
    }

    /// <summary>
    /// Staff console Task 15: <c>GET /email/own-domain?rooftopId=</c>, the unit's own domain and its DNS records with SendGrid's per-record state
    /// (<see cref="SendGridProvisioning.OwnDomainRecordsAsync"/>). Read only: no provisioning lock, no step written, no provisioning audit row
    /// (reading the dealer's key is audited as any key read). Problems as the actions'.
    /// </summary>
    private static async Task<IResult> OwnDomainRecordsAsync(
        Guid tenantId, Guid? rooftopId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        SendGridProvisioning provisioning, ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        SendGridProvisioning.OwnDomainRecords? records;
        ProvisioningResult.Problem? problem;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();
            (records, problem) = await provisioning.OwnDomainRecordsAsync(db, tenantId, rooftopId, ct);
        }

        LogRead(Logger(loggers), subject, tenantId, problem?.ReasonCode ?? "ok");
        return problem is not null ? Provisioned(problem) : TypedResults.Ok(records);
    }

    private static async Task<IResult> CampaignTextAsync(
        Guid tenantId, Guid? rooftopId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request,
        TwilioProvisioning provisioning, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        await using var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct);
        await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
        if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
            return OpsSettingsEndpoints.TenantNotFound();
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return SettingsEndpoints.RooftopNotFound();
        return TypedResults.Ok(new CampaignTextView(rooftopId, await provisioning.CampaignTextAsync(db, tenantId, rooftopId, ct)));
    }

    /// <summary>
    /// Runs one provisioning action on the platform login with the tenant pinned and no transaction open (the service opens its own short ones,
    /// never across a provider call), under the operator's audit actor (tier Operator); maps its result.
    /// </summary>
    internal static async Task<IResult> ProvisionAsync(
        Guid tenantId, string action, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, ILoggerFactory loggers,
        Func<PlatformDbContext, string, Task<ProvisioningResult>> run, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        ProvisioningResult result;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
                result = await run(db, subject);
        }

        LogProvisioned(Logger(loggers), subject, action, tenantId, result is ProvisioningResult.Problem p ? p.ReasonCode : "ok");
        return Provisioned(result);
    }

    internal static IResult Provisioned(ProvisioningResult result)
    {
        if (result is ProvisioningResult.Ok ok)
            return TypedResults.Ok(ok.View);
        var problem = (ProvisioningResult.Problem)result;
        // Plan 5 Task 8: a refusal with its own short explanation (never a credential, a URL or personal data).
        if (problem.Detail is not null && problem.Kind == ProvisioningProblemKind.Conflict)
        {
            var detailed = new Dictionary<string, object?> { ["reasonCode"] = problem.ReasonCode };
            // Staff console Task 15: the hosts a webhook refusal is about, as data (host names only), so a confirmation never parses the detail.
            if (problem.WebhookHosts is not null)
                detailed["webhookHosts"] = problem.WebhookHosts;
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ProvisioningFailed, "The action could not run.", problem.Detail, detailed);
        }
        var extensions = new Dictionary<string, object?> { ["reasonCode"] = problem.ReasonCode };
        if (problem.View is not null)
            extensions["step"] = problem.View;
        return problem.Kind switch
        {
            ProvisioningProblemKind.Invalid => SettingsEndpoints.Invalid(problem.Field ?? "", problem.ReasonCode == "invalid" ? "Not valid." : problem.ReasonCode),
            ProvisioningProblemKind.NotFound => SettingsEndpoints.RooftopNotFound(),
            ProvisioningProblemKind.OutOfOrder => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingOutOfOrder,
                "An earlier onboarding step is not done.", $"Finish \"{problem.BlockingStep}\" first.",
                new Dictionary<string, object?> { ["blockingStep"] = problem.BlockingStep, ["reasonCode"] = problem.ReasonCode }),
            ProvisioningProblemKind.PreconditionRequired => Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
                "This update needs an If-Match header.", "Send the ETag from your last read of this resource as If-Match."),
            ProvisioningProblemKind.PreconditionFailed => IfMatch.Stale(),
            ProvisioningProblemKind.Forbidden => Problems.Result(StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Not allowed while impersonating."),
            ProvisioningProblemKind.NotConfigured => Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ForSlug(problem.ReasonCode),
                "Provisioning is not configured on this host.", "A platform setting it needs is missing.", extensions),
            ProvisioningProblemKind.ProviderRejected => Problems.Result(StatusCodes.Status422UnprocessableEntity, ProblemTypes.ProvisioningFailed,
                "The provider refused the request.", null, extensions),
            ProvisioningProblemKind.ProviderAuthFailed or ProvisioningProblemKind.ProviderUnknown => Problems.Result(StatusCodes.Status502BadGateway,
                ProblemTypes.ProvisioningFailed, "The provider call did not complete.", null, extensions),
            ProvisioningProblemKind.ProviderUnavailable => Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ProvisioningFailed,
                "The provider is unavailable.", null, extensions),
            _ => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ProvisioningFailed, "The action could not run.", null, extensions),
        };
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
        OnboardingWriteResult.ProfileInReview => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.ProvisioningFailed,
            "The business profile is under review.", "It cannot be changed while the provider reviews it.",
            new Dictionary<string, object?> { ["reasonCode"] = "business-profile-in-review" }),
        OnboardingWriteResult.ProfileMissing => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingProfileMissing,
            "The brand unit has no business profile.", "Store the business profile (PUT .../onboarding/business-profile) first."),
        OnboardingWriteResult.BrandRegistered => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingBrandRegistered,
            "The rooftop's brand is registered.", "A rooftop brand unit can be reverted only before its brand step is done."),
        OnboardingWriteResult.BrandSubmitted submitted => Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OnboardingBrandSubmitted,
            "The rooftop's brand unit holds provider objects.",
            "A rooftop brand unit can be reverted only before anything was created at the provider for it.",
            new Dictionary<string, object?> { ["reasonCode"] = submitted.ReasonCode }),
        _ => throw new InvalidOperationException($"Unhandled onboarding result {result.GetType().Name}."),
    };

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger(typeof(OpsOnboardingEndpoints).FullName!);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} did {Action} on onboarding step {StepId} of tenant {TenantId}")]
    private static partial void LogChanged(ILogger logger, string operatorId, string action, Guid stepId, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} ran onboarding provisioning {Action} for tenant {TenantId}: {Outcome}")]
    private static partial void LogProvisioned(ILogger logger, string operatorId, string action, Guid tenantId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} read the own-domain records of tenant {TenantId}: {Outcome}")]
    private static partial void LogRead(ILogger logger, string operatorId, Guid tenantId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} reverted the brand unit of rooftop {RooftopId} of tenant {TenantId}")]
    private static partial void LogReverted(ILogger logger, string operatorId, Guid rooftopId, Guid tenantId);
}
