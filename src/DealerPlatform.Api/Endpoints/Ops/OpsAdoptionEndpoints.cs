using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Settings;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Api.Endpoints.Ops;

/// <summary>
/// Plan 5 Task 8: <c>/ops/tenants/{tenantId}/onboarding/sms</c>, bring-your-own Twilio (<see cref="TwilioAdoption"/>) for a tenant whose SMS
/// account is its own (<c>sms.dealerOwnedAccount</c>). The conventions of <see cref="OpsOnboardingEndpoints"/>: a full operator session, the
/// platform login with the tenant pinned, impersonation refused (403), actions serialised per tenant (409 <c>provisioning-busy</c>), the same
/// problem mapping, and an <c>Ops:ProvisionSms</c> audit row naming the operator. The actions are idempotent commands, so If-Match is not
/// required on them (as the provisioning actions). Nothing here creates anything in the dealer's account; the only change is the adopted
/// service's two webhook URLs.
/// <list type="bullet">
/// <item><c>GET /adoption?rooftopId=</c>: the account's messaging services, each with its campaign status, numbers and webhook host names
/// (never the URLs, which can carry another system's token; <c>inboundIsOurs</c> / <c>statusIsOurs</c> when already ours), and
/// <c>truncated</c> when the account has more than were read. Read-only: no provisioning lock. 409 <c>not-dealer-owned</c>, <c>dealer-connection-missing</c>,
/// <c>dealer-keys-not-verified</c>; 502 / 503 when Twilio refuses the keys or does not answer.</item>
/// <item><c>POST /adopt-service</c> <c>{rooftopId?, messagingServiceSid, replaceWebhooks}</c>: adopts the service (409 <c>campaign-not-approved</c>,
/// <c>no-numbers</c>, <c>inbound-webhook-on-number</c>, <c>service-not-found</c>, <c>service-already-adopted</c>, or
/// <c>webhooks-would-be-replaced</c> whose detail names the current webhook hosts, never the URLs).</item>
/// <item><c>POST /adopt-number</c> <c>{rooftopId, phoneNumberSid}</c>: makes a number of the adopted service the rooftop's sender (409
/// <c>onboarding-out-of-order</c> before the service is adopted, <c>number-not-in-service</c>, <c>number-assigned-to-another-rooftop</c>).</item>
/// </list>
/// <para>
/// Plan 5 Task 9: <c>POST /ops/tenants/{tenantId}/onboarding/email/adopt</c> <c>{replaceWebhook}</c>, bring-your-own SendGrid
/// (<see cref="SendGridAdoption.ConnectAsync"/>) for a tenant whose email account is its own (<c>email.dealerOwnedAccount</c>): the signed event
/// webhook in the dealer's account (added beside the dealer's own when its plan allows, else replacing the single one only with
/// <c>replaceWebhook: true</c>), and <c>EmailGroup</c> <c>subuser</c> and <c>subdomain</c> Done, adopted. Same conventions, with an
/// <c>Ops:ProvisionEmail</c> audit row. 409 <c>not-dealer-owned</c>, <c>dealer-connection-missing</c>, <c>dealer-keys-not-verified</c>,
/// <c>webhooks-would-be-replaced</c> (its detail names the current webhook hosts, never the URLs), <c>webhook-limit-reached</c>; 422 / 502 / 503
/// when SendGrid refuses (<c>sendgrid-http-{status}</c>, <c>sendgrid-auth-failed</c>) or does not answer. Re-running it repairs drift the
/// reconciler reported (<c>webhooks-changed</c>).
/// </para>
/// </summary>
public static partial class OpsAdoptionEndpoints
{
    public sealed record OpsAdoptServiceRequest(Guid? RooftopId, string? MessagingServiceSid, bool? ReplaceWebhooks);

    public sealed record OpsAdoptNumberRequest(Guid? RooftopId, string? PhoneNumberSid);

    public sealed record AdoptionView(IReadOnlyList<AdoptionService> Services, bool Truncated);

    public sealed record OpsConnectEmailRequest(bool? ReplaceWebhook);

    public static IEndpointRouteBuilder MapOpsAdoptionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/onboarding/sms", "Onboarding");
        group.MapGet("/adoption", ListAsync).WithName("listSmsAdoptionCandidates").Produces<AdoptionView>();
        group.MapPost("/adopt-service", (Guid tenantId, OpsAdoptServiceRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioAdoption adoption, ILoggerFactory loggers, CancellationToken ct) =>
            string.IsNullOrWhiteSpace(body.MessagingServiceSid)
                ? Task.FromResult(SettingsEndpoints.Invalid("messagingServiceSid", "Required."))
                : OpsOnboardingEndpoints.ProvisionAsync(tenantId, "adopt-service", context, connections, request, loggers,
                    (db, actor) => adoption.AdoptServiceAsync(db, tenantId, body.RooftopId, body.MessagingServiceSid, body.ReplaceWebhooks ?? false, actor, ct), ct))
            .WithName("adoptSmsService").Produces<ProvisioningView>();
        group.MapPost("/adopt-number", (Guid tenantId, OpsAdoptNumberRequest body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, TwilioAdoption adoption, ILoggerFactory loggers, CancellationToken ct) =>
            body.RooftopId is not { } rooftopId || rooftopId == Guid.Empty
                ? Task.FromResult(SettingsEndpoints.Invalid("rooftopId", "Required."))
                : string.IsNullOrWhiteSpace(body.PhoneNumberSid)
                    ? Task.FromResult(SettingsEndpoints.Invalid("phoneNumberSid", "Required."))
                    : OpsOnboardingEndpoints.ProvisionAsync(tenantId, "adopt-number", context, connections, request, loggers,
                        (db, actor) => adoption.AdoptNumberAsync(db, tenantId, rooftopId, body.PhoneNumberSid, actor, ct), ct))
            .WithName("adoptSmsNumber").Produces<ProvisioningView>();

        // Plan 5 Task 9: bring-your-own SendGrid.
        var email = OpsSettingsEndpoints.OperatorGroup(app, "/ops/tenants/{tenantId:guid}/onboarding/email", "Onboarding");
        email.MapPost("/adopt", (Guid tenantId, OpsConnectEmailRequest? body, HttpContext context, ApiConnectionStrings connections,
                RequestTenantContext request, SendGridAdoption adoption, ILoggerFactory loggers, CancellationToken ct) =>
            OpsOnboardingEndpoints.ProvisionAsync(tenantId, "email-adopt", context, connections, request, loggers,
                (db, actor) => adoption.ConnectAsync(db, tenantId, body?.ReplaceWebhook ?? false, actor, ct), ct))
            .WithName("adoptEmailAccount").Produces<ProvisioningView>();
        return app;
    }

    /// <summary>Reads the dealer's account on the platform login with the tenant pinned, with no transaction open and no provisioning lock (it changes nothing).</summary>
    private static async Task<IResult> ListAsync(
        Guid tenantId, Guid? rooftopId, HttpContext context, ApiConnectionStrings connections, RequestTenantContext request, TwilioAdoption adoption,
        ILoggerFactory loggers, CancellationToken ct)
    {
        var subject = OpsEndpoints.Subject(context);
        AdoptionCandidates candidates;
        await using (var connection = await OpsEndpoints.OpenAsync(connections, tenantId, subject, request, ct))
        {
            await using var db = OpsSettingsEndpoints.Context(connection, tenantId, request);
            if (!await db.Set<Tenant>().AnyAsync(t => t.Id == tenantId, ct))
                return OpsSettingsEndpoints.TenantNotFound();
            using (db.BeginAuditActor(new AuditActor(nameof(EditableBy.Operator), null)))
                candidates = await adoption.ListAsync(db, tenantId, rooftopId, ct);
        }

        LogListed(loggers.CreateLogger(typeof(OpsAdoptionEndpoints).FullName!), subject, tenantId, candidates.Problem?.ReasonCode ?? "ok");
        return candidates.Problem is { } problem
            ? OpsOnboardingEndpoints.Provisioned(problem)
            : TypedResults.Ok(new AdoptionView(candidates.Services, candidates.Truncated));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Operator {OperatorId} listed the SMS adoption candidates of tenant {TenantId}: {Outcome}")]
    private static partial void LogListed(ILogger logger, string operatorId, Guid tenantId, string outcome);
}
