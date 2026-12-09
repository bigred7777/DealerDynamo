using System.Data;
using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// Job <see cref="CrmEvents.OnboardingReconcileJob"/> (Plan 4 Task 12, spec 7.7: the polling backstop for brand and campaign status). refId is
/// the tenant id. Scheduled only for a tenant with a step WaitingOnProvider (by provisioning, <see cref="ScheduleAsync"/>); each run polls
/// every such step and reschedules itself <see cref="Interval"/> later while any still waits, else cancels itself (no next run).
/// <list type="bullet">
/// <item><c>SmsBrand/business-profile</c>: the Trust Hub customer profile (ProviderRef): <c>twilio-approved</c> → Done;
/// <c>twilio-rejected</c> → ActionRequired <c>trust-hub-rejected</c>.</item>
/// <item><c>SmsBrand/brand</c>: the A2P brand registration: <c>APPROVED</c> → Done; <c>FAILED</c> → ActionRequired <c>brand-failed</c>
/// (with Twilio's numeric error code when it gives one: <c>brand-failed:30794</c>).</item>
/// <item><c>SmsBrand/campaign</c>: the campaign under the unit's messaging service: <c>VERIFIED</c> → Done; <c>FAILED</c> → ActionRequired
/// <c>campaign-failed[:code]</c>. Plan 4 Task 14: when the campaign reports an MPS (<c>mps</c>, or <c>rate_limits.{carrier}.mps</c>, the lowest),
/// MPS × 60 rounded down (capped at 6000) is stored as the step's <c>throughputPerMinute</c> (<see cref="Campaigns.BrandThroughput"/>), source
/// <c>twilio</c>; never over a value an operator set (fix round 1, M3).</item>
/// <item><c>SmsRooftop/test-send</c>: the test message (ProviderRef its id): Delivered → Done; Failed → ActionRequired
/// <c>test-send-failed[:code]</c>.</item>
/// <item>Plan 4 Task 13, <c>EmailGroup/subdomain</c>: the domain authentication (ProviderRef its id) is validated with the SendGrid parent
/// key <c>on-behalf-of</c> the group's subuser: valid → Done; not yet → still waiting (DNS propagating); gone → ActionRequired
/// <c>provider-object-missing</c>; refused → ActionRequired <c>sendgrid-http-{status}</c>. <c>EmailGroup/test-send</c>: as the SMS test send.</item>
/// <item>Plan 5 Task 9, a dealer-owned email channel's adopted <c>EmailGroup/subdomain</c> (Done): its event webhook in the dealer's own account,
/// read with the dealer's own key and no <c>on-behalf-of</c>, must still be enabled on our active route key's URL with the CRM's events and
/// signed with the key we store; otherwise ActionRequired <c>webhooks-changed</c> (the channel leaves Live). Reads only: drift is reported,
/// never repaired (re-running the connect action repairs it). Review fix round 1: a 403 records <c>sendgrid-forbidden</c> and a 401
/// <c>sendgrid-auth-failed</c> (and marks the connection AuthFailed, which stops sends) on the step, which stays Done; both clear by themselves
/// when a later check passes (after a 401, once a verified key PUT has made the connection Active again). A pending webhook key from the connect
/// action that SendGrid carries is promoted and, as the connect action would have, the connect steps are recorded Done and adopted.</item>
/// </list>
/// The provider's free text (a rejection's reason) is never stored or logged: only these codes (ruling 5). A 401 on a managed step marks the
/// unit's connection AuthFailed and the step ActionRequired <c>twilio-auth-failed</c> (ruling 6); on an adopted (dealer-owned) service's check it
/// marks the connection AuthFailed and records the code on the step, which stays Done, and a 403 there records <c>twilio-forbidden</c> (final
/// review B1); a provider object that is gone is ActionRequired
/// <c>provider-object-missing</c>; Twilio unavailable leaves the step waiting. Steps whose create had an unknown outcome (InProgress) are not
/// touched: the operator's next call looks them up and reuses what was created. Runs under the tenant's provisioning application lock
/// (transaction-owned), so it never interleaves with an operator's action; a held lock reschedules the run a minute later. Polls with the
/// unit's own subaccount credentials (<see cref="ConnectionSecretReader"/>), never the parent account's. Logs ids and codes only. Scoped.
/// </summary>
public sealed partial class OnboardingReconcilerJobHandler : IScheduledJobHandler
{
    private readonly TwilioProvisioningClient _client;
    private readonly SendGridProvisioningClient? _sendGrid;
    private readonly string? _sendGridParentKey;
    private readonly Lazy<ConnectionSecretReader> _secrets;
    private readonly Lazy<OnboardingService> _onboarding;
    private readonly Lazy<ProviderConnectionService> _connections;
    private readonly TimeProvider _time;
    private readonly ILogger<OnboardingReconcilerJobHandler> _logger;
    private readonly Lazy<ProviderWebhookRouteService>? _routes;
    private readonly TimeSpan _retiredGrace;
    private readonly string? _webhooksBaseUrl;

    /// <summary>
    /// The DI constructor. The scheduler instantiates every handler to read its <see cref="Kind"/>, so the services that need the field encryptor
    /// (and so the key-encryption key) are resolved on first use, not here: listing handlers at startup never depends on the KEK.
    /// </summary>
    public OnboardingReconcilerJobHandler(
        TwilioProvisioningClient client, IServiceProvider services, IConfiguration configuration, TimeProvider time,
        ILogger<OnboardingReconcilerJobHandler> logger)
        : this(client, new Lazy<ConnectionSecretReader>(services.GetRequiredService<ConnectionSecretReader>),
            new Lazy<OnboardingService>(services.GetRequiredService<OnboardingService>),
            new Lazy<ProviderConnectionService>(services.GetRequiredService<ProviderConnectionService>), time, logger, BatchSize(configuration),
            services.GetService<SendGridProvisioningClient>(), configuration[MessagingProviders.SendGridParentApiKeyKey],
            new Lazy<ProviderWebhookRouteService>(services.GetRequiredService<ProviderWebhookRouteService>), ProviderWebhookRouteService.RetiredGrace(configuration),
            MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]))
    {
    }

    /// <summary>With explicit services (tests).</summary>
    internal OnboardingReconcilerJobHandler(
        TwilioProvisioningClient client, ConnectionSecretReader secrets, OnboardingService onboarding, ProviderConnectionService connections,
        TimeProvider time, ILogger<OnboardingReconcilerJobHandler> logger, int batchSize = DefaultBatchSize,
        SendGridProvisioningClient? sendGrid = null, string? sendGridParentKey = null, ProviderWebhookRouteService? routes = null,
        string? webhooksPublicBaseUrl = null)
        : this(client, new Lazy<ConnectionSecretReader>(secrets), new Lazy<OnboardingService>(onboarding), new Lazy<ProviderConnectionService>(connections),
            time, logger, batchSize, sendGrid, sendGridParentKey, routes is null ? null : new Lazy<ProviderWebhookRouteService>(routes),
            ProviderWebhookRouteService.DefaultRetiredGrace, MessagingProviders.NormalizePublicBaseUrl(webhooksPublicBaseUrl))
    {
    }

    private OnboardingReconcilerJobHandler(
        TwilioProvisioningClient client, Lazy<ConnectionSecretReader> secrets, Lazy<OnboardingService> onboarding,
        Lazy<ProviderConnectionService> connections, TimeProvider time, ILogger<OnboardingReconcilerJobHandler> logger, int batchSize,
        SendGridProvisioningClient? sendGrid, string? sendGridParentKey, Lazy<ProviderWebhookRouteService>? routes, TimeSpan retiredGrace,
        string? webhooksBaseUrl)
    {
        _webhooksBaseUrl = webhooksBaseUrl;
        _routes = routes;
        _retiredGrace = retiredGrace;
        _batchSize = batchSize;
        _sendGrid = sendGrid;
        _sendGridParentKey = string.IsNullOrWhiteSpace(sendGridParentKey) ? null : sendGridParentKey.Trim();
        _client = client;
        _secrets = secrets;
        _onboarding = onboarding;
        _connections = connections;
        _time = time;
        _logger = logger;
    }

    private ConnectionSecretReader Secrets => _secrets.Value;

    private OnboardingService Onboarding => _onboarding.Value;

    private ProviderConnectionService Connections => _connections.Value;

    /// <summary>How often the reconciler polls while a step waits (global constraint: 15 minutes).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>The <c>UpdatedByName</c> of the steps it moves.</summary>
    public const string Actor = "onboarding-reconciler";

    public string Kind => CrmEvents.OnboardingReconcileJob;

    /// <summary>Fix round 1 (M3): the most waiting steps one run polls (setting <see cref="BatchSizeKey"/>, 1 to 100, default 10).</summary>
    public const string BatchSizeKey = "Crm:Onboarding:ReconcileBatchSize";

    public const int DefaultBatchSize = 10;

    /// <summary>When a run left polled steps for later (the cap), the next run is this soon.</summary>
    public static readonly TimeSpan ContinueAfter = TimeSpan.FromMinutes(1);

    private readonly int _batchSize;

    /// <summary><see cref="BatchSizeKey"/>, or the default when unset.</summary>
    /// <exception cref="InvalidOperationException">Set but not a whole number from 1 to 100 (names the setting, never the value).</exception>
    public static int BatchSize(IConfiguration configuration)
    {
        var raw = configuration[BatchSizeKey];
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultBatchSize;
        return int.TryParse(raw.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 100
            ? n
            : throw new InvalidOperationException($"Setting '{BatchSizeKey}' must be a whole number from 1 to 100.");
    }

    /// <summary>
    /// The steps this reconciler handles (fix round 1, M3): SmsBrand business-profile, brand and campaign with a ProviderRef, and the rooftop's
    /// test send with its message id, while WaitingOnProvider. Nothing else keeps it scheduled.
    /// </summary>
    private static IQueryable<MessagingOnboarding> Pollable(PlatformDbContext db) =>
        db.Set<MessagingOnboarding>().Where(o =>
            (o.Status == OnboardingStepStatus.WaitingOnProvider && o.ProviderRef != null
             && ((o.Track == OnboardingTrack.SmsBrand
                  && (o.Step == OnboardingSteps.BusinessProfile || o.Step == OnboardingSteps.Brand || o.Step == OnboardingSteps.Campaign))
                 || (o.Track == OnboardingTrack.SmsRooftop && o.Step == OnboardingSteps.TestSend)
                 // Plan 4 Task 13: the group's subdomain validation and test email.
                 || (o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null && (o.Step == OnboardingSteps.Subdomain || o.Step == OnboardingSteps.TestSend))))
            // Final fix wave (F1): a Done test-send following the test message of a re-run (it stays Done whatever that message's outcome).
            || (o.Status == OnboardingStepStatus.Done && o.LastError == TestSendPending && o.ProviderRef != null && o.Step == OnboardingSteps.TestSend
                && (o.Track == OnboardingTrack.SmsRooftop || (o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null)))
            // Plan 5 Task 8: an adopted (dealer-owned) unit's messaging service, re-checked for drift while Done.
            || (o.Track == OnboardingTrack.SmsBrand && o.Step == OnboardingSteps.MessagingService && o.Status == OnboardingStepStatus.Done
                && o.ProviderRef != null && o.ConfigJson != null && o.ConfigJson.Contains(OnboardingService.AdoptedMarker))
            // Plan 5 Task 9: a dealer-owned email channel's event webhook (the adopted subdomain step), re-checked for drift while Done.
            // Review fix round 1: also while it carries an error this check set itself (403, 401), so it clears when the check next passes.
            || (o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null && o.Step == OnboardingSteps.Subdomain && o.Status == OnboardingStepStatus.Done
                && (o.LastError == null || o.LastError == SendGridAdoption.ForbiddenCode || o.LastError == SendGridAdoption.AuthFailedCode)
                && o.ProviderRef != null && o.ConfigJson != null && o.ConfigJson.Contains(OnboardingService.AdoptedMarker))
            // Final fix wave (F6): a staged webhook key the provider has but that was not promoted.
            || (o.LastError == WebhookPromotion.PendingCode
                && ((o.Track == OnboardingTrack.SmsBrand && o.Step == OnboardingSteps.MessagingService)
                    || (o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null && o.Step == OnboardingSteps.Subdomain))));

    /// <summary>
    /// Final fix wave (F1): the LastError of a Done <c>test-send</c> step while the test message of a re-run is in flight. The reconciler replaces
    /// it with the outcome (null when delivered, <c>test-send-failed[:code]</c>, <c>test-send-missing</c>) and never demotes the step.
    /// </summary>
    public const string TestSendPending = "test-send-pending";

    /// <summary>Final fix wave (F7): the most one step's poll may take (the provisioning clients time out at 30 s).</summary>
    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(35);

    /// <summary>
    /// Final fix wave (F7): a run starts no new poll after this long; the rest continue <see cref="ContinueAfter"/> later. With
    /// <see cref="StepTimeout"/> a run stays under 95 s, inside the scheduler's 120 s lease less its margin, whatever the batch size.
    /// </summary>
    public static readonly TimeSpan RunBudget = TimeSpan.FromSeconds(60);

    /// <summary>Schedules the tenant's reconciler <see cref="Interval"/> after <paramref name="nowUtc"/>, on the caller's context and transaction.</summary>
    public static Task ScheduleAsync(PlatformDbContext db, Guid tenantId, DateTime nowUtc, CancellationToken ct) =>
        new SqlJobScheduler(db).ScheduleAsync(CrmEvents.OnboardingReconcileJob, tenantId, DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) + Interval, ct);

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("The onboarding reconciler needs a tenant context.");
        var now = _time.GetUtcNow().UtcDateTime;
        var jobs = new SqlJobScheduler(db);

        // Both provisioning locks of the tenant (SMS and, Plan 4 Task 13, email), transaction-owned: never interleaved with an operator's action.
        var granted = await TryLockAsync(db, TwilioProvisioning.LockResource(tenantId), ct) && await TryLockAsync(db, SendGridProvisioning.LockResource(tenantId), ct);
        if (!granted)
        {
            await jobs.ScheduleAsync(Kind, job.RefId, now + TimeSpan.FromMinutes(1), ct);
            return;
        }

        // At most the batch per run, in random order, so steps that keep waiting cannot starve the others (no polling cursor is stored).
        var waiting = await Pollable(db).AsNoTracking().OrderBy(o => Guid.NewGuid()).Take(_batchSize + 1).ToListAsync(ct);
        var more = waiting.Count > _batchSize;
        if (more)
            waiting.RemoveAt(waiting.Count - 1);
        // Final fix wave (F7): one step's failure never ends the run or the job: every exception but the job's own cancellation is caught per
        // step (each with its own timeout), and the run reschedules itself while anything is pollable. Only a failure that doomed the scheduler's
        // transaction (nothing more can be written in it) is rethrown, for the scheduler's retry; an operator's next action revives a job that
        // gave up (it reschedules the reconciler).
        var started = _time.GetUtcNow();
        var budgetCut = false;
        for (var i = 0; i < waiting.Count; i++)
        {
            if (i > 0 && _time.GetUtcNow() - started >= RunBudget)
            {
                budgetCut = true;
                break;
            }
            var step = waiting[i];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(StepTimeout);
            try
            {
                await ReconcileAsync(db, tenantId, step, timeout.Token);
            }
            catch (SecretAccessDeniedException)
            {
                // Not reachable in the Workers (no impersonation); left waiting.
            }
            catch (ConnectionSecretNotFoundException)
            {
                LogPolled(_logger, tenantId, step.Id, "secret-missing");
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                LogStepFailed(_logger, tenantId, step.Id, e.GetType().Name);
                db.ChangeTracker.Clear();
                if (await TransactionDoomedAsync(db, ct))
                    throw;
            }
        }

        // Patch after re-review (N4): the next run is booked from the clock now, not from the run's start (a long run would otherwise book a
        // continuation already due). A run the batch cap cut short continues a minute later; one the time budget cut (slow polls) waits the
        // normal interval, so slow polls never run back to back.
        var next = _time.GetUtcNow().UtcDateTime;
        if (more && !budgetCut)
            await jobs.ScheduleAsync(Kind, job.RefId, next + ContinueAfter, ct);
        else if (budgetCut || await Pollable(db).AnyAsync(ct))
            await jobs.ScheduleAsync(Kind, job.RefId, next + Interval, ct);
        else
            await jobs.CancelAsync(Kind, job.RefId, ct);
    }

    /// <summary>
    /// Whether the context's transaction can no longer commit: XACT_STATE() is -1 (doomed) or 0 (rolled back underneath, as a cancelled command
    /// does under XACT_ABORT).
    /// </summary>
    private static async Task<bool> TransactionDoomedAsync(PlatformDbContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            return false;
        try
        {
            return (await db.Database.SqlQueryRaw<int>("SELECT CAST(XACT_STATE() AS int) AS Value").ToListAsync(ct)).Single() != 1;
        }
        catch (SqlException)
        {
            return true;
        }
    }

    private static async Task<bool> TryLockAsync(PlatformDbContext db, string resource, CancellationToken ct) =>
        (await db.Database.SqlQueryRaw<int>(
            "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0; SELECT @r AS Value",
            new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = resource }).ToListAsync(ct)).Single() >= 0;

    private async Task ReconcileAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (step.LastError == WebhookPromotion.PendingCode)
        {
            await PromotionAsync(db, tenantId, step, ct);
            return;
        }
        if (step.Step == OnboardingSteps.TestSend && step.Track is OnboardingTrack.SmsRooftop or OnboardingTrack.EmailGroup)
        {
            await TestSendAsync(db, tenantId, step, ct);
            return;
        }
        if (step.Track == OnboardingTrack.EmailGroup && step.Step == OnboardingSteps.Subdomain && step.Status == OnboardingStepStatus.Done
            && OnboardingService.IsAdopted(step.ConfigJson))
        {
            await AdoptedWebhookAsync(db, tenantId, step, ct);
            return;
        }
        if (step.Track == OnboardingTrack.EmailGroup && step.Step == OnboardingSteps.Subdomain)
        {
            await SubdomainAsync(db, tenantId, step, ct);
            return;
        }
        if (step.Track == OnboardingTrack.SmsBrand && step.Step == OnboardingSteps.MessagingService && step.Status == OnboardingStepStatus.Done
            && OnboardingService.IsAdopted(step.ConfigJson))
        {
            await AdoptedServiceAsync(db, tenantId, step, ct);
            return;
        }
        if (step.Track != OnboardingTrack.SmsBrand || string.IsNullOrEmpty(step.ProviderRef)
            || step.Step is not (OnboardingSteps.BusinessProfile or OnboardingSteps.Brand or OnboardingSteps.Campaign))
            return;
        var unitConnection = await TwilioProvisioning.UnitConnectionAsync(db, step.RooftopId, ct);
        // Plan 5 Task 8: the platform's checks of what it registered in a subaccount do not apply to a dealer-owned unit (it registered nothing).
        if (unitConnection is { Ownership: ConnectionOwnership.Dealer })
        {
            LogPolled(_logger, tenantId, step.Id, "dealer-owned-skipped");
            return;
        }
        if (unitConnection is not { } connection
            || TwilioProvisioning.ConfigValue(connection, "subaccountSid") is not { Length: > 0 } subaccount || connection.SecretVersion < 1)
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        var credentials = await Secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
        if (string.IsNullOrEmpty(credentials.TwilioAuthToken))
            return;
        var auth = new TwilioAuth(subaccount, credentials.TwilioAuthToken);
        var reference = Uri.EscapeDataString(step.ProviderRef);

        TwilioCallResult result;
        string statusMember;
        switch (step.Step)
        {
            case OnboardingSteps.BusinessProfile:
                result = await _client.GetAsync(TwilioApiHost.TrustHub, auth, $"/v1/CustomerProfiles/{reference}", ct);
                statusMember = "status";
                break;
            case OnboardingSteps.Brand:
                result = await _client.GetAsync(TwilioApiHost.Messaging, auth, $"/v1/a2p/BrandRegistrations/{reference}", ct);
                statusMember = "status";
                break;
            default:
                if (TwilioProvisioning.ConfigValue(connection, "messagingServiceSid") is not { Length: > 0 } service)
                {
                    LogPolled(_logger, tenantId, step.Id, "messaging-service-missing");
                    return;
                }
                result = await _client.GetAsync(TwilioApiHost.Messaging, auth, $"/v1/Services/{Uri.EscapeDataString(service)}/Compliance/Usa2p/{reference}", ct);
                statusMember = "campaign_status";
                break;
        }

        switch (result)
        {
            case TwilioCallResult.Ok ok:
                // Plan 4 Task 14: a campaign that reports its MPS stores it (× 60, rounded down) for campaign pacing, whatever its status.
                if (step.Step == OnboardingSteps.Campaign && Campaigns.BrandThroughput.PerMinuteFromCampaign(ok.Body) is { } perMinute)
                {
                    var stored = await Onboarding.SetCampaignThroughputAsync(db, tenantId, step.RooftopId, perMinute, Campaigns.BrandThroughput.SourceTwilio, Actor, null, ct);
                    LogPolled(_logger, tenantId, step.Id, stored is OnboardingWriteResult.Ok ? "throughput-stored" : "throughput-refused:" + stored.GetType().Name);
                }
                var status = TwilioProvisioningClient.Text(ok.Body, statusMember);
                var (next, code) = (step.Step, status) switch
                {
                    (OnboardingSteps.BusinessProfile, "twilio-approved") => (OnboardingStepStatus.Done, null),
                    (OnboardingSteps.BusinessProfile, "twilio-rejected") => (OnboardingStepStatus.ActionRequired, "trust-hub-rejected"),
                    (OnboardingSteps.Brand, "APPROVED") => (OnboardingStepStatus.Done, null),
                    (OnboardingSteps.Brand, "FAILED") => (OnboardingStepStatus.ActionRequired, WithCode("brand-failed", ok.Body)),
                    (OnboardingSteps.Campaign, "VERIFIED") => (OnboardingStepStatus.Done, null),
                    (OnboardingSteps.Campaign, "FAILED") => (OnboardingStepStatus.ActionRequired, WithCode("campaign-failed", ok.Body)),
                    _ => (OnboardingStepStatus.WaitingOnProvider, (string?)null),
                };
                if (next != OnboardingStepStatus.WaitingOnProvider)
                    await MoveAsync(db, tenantId, step, next, code, ct);
                break;
            case TwilioCallResult.AuthFailed:
                await Connections.MarkAuthFailedAsync(db, connection.Id, TwilioProvisioning.AuthFailedCode, ct);
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, TwilioProvisioning.AuthFailedCode, ct);
                break;
            case TwilioCallResult.NotFound:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, "provider-object-missing", ct);
                break;
            case TwilioCallResult.Rejected rejected:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, TwilioProvisioningClient.ReasonCode(rejected), ct);
                break;
            default:
                LogPolled(_logger, tenantId, step.Id, TwilioProvisioning.ProviderUnavailableCode);
                break;
        }
    }

    /// <summary>Plan 4 Task 13: validates the group's waiting domain authentication (parent key <c>on-behalf-of</c> its subuser).</summary>
    private async Task SubdomainAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (_sendGrid is null || _sendGridParentKey is null)
        {
            LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ParentNotConfigured);
            return;
        }
        if (await SendGridProvisioning.GroupConnectionAsync(db, ct) is not { } connection)
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        // Plan 5 Task 9: the platform's subdomain is never set up in a dealer's own account (and the parent key is never used for it).
        if (connection.Ownership == ConnectionOwnership.Dealer)
        {
            LogPolled(_logger, tenantId, step.Id, "dealer-owned-skipped");
            return;
        }
        if (SendGridProvisioning.Config(connection) is not { Subuser: { } subuser })
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        var result = await _sendGrid.PostAsync(_sendGridParentKey, subuser,
            $"/v3/whitelabel/domains/{Uri.EscapeDataString(step.ProviderRef!)}/validate", new { }, ct);
        switch (result)
        {
            case SendGridCallResult.Ok ok when SendGridProvisioningClient.Flag(ok.Body, "valid"):
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.Done, null, ct);
                break;
            case SendGridCallResult.NotFound:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, "provider-object-missing", ct);
                break;
            case SendGridCallResult.Rejected rejected:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, SendGridProvisioningClient.ReasonCode(rejected), ct);
                break;
            case SendGridCallResult.AuthFailed:
                // The platform's parent key, not the dealer's connection: left waiting, for the operators' attention.
                LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ParentAuthFailedCode);
                break;
            default:
                LogPolled(_logger, tenantId, step.Id, "domain-not-valid-yet");
                break;
        }
    }

    private async Task TestSendAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (!Guid.TryParse(step.ProviderRef, out var messageId))
            return;
        // Final fix wave (F1): a Done step (a live channel's re-run) is never demoted: the outcome is only its LastError.
        var failed = step.Status == OnboardingStepStatus.Done ? OnboardingStepStatus.Done : OnboardingStepStatus.ActionRequired;
        var message = await db.Set<Message>().AsNoTracking().Where(m => m.Id == messageId)
            .Select(m => new { m.DeliveryStatus, m.ProviderFailureCode }).SingleOrDefaultAsync(ct);
        if (message is null)
            await MoveAsync(db, tenantId, step, failed, "test-send-missing", ct);
        else if (message.DeliveryStatus == DeliveryStatus.Delivered)
            await MoveAsync(db, tenantId, step, OnboardingStepStatus.Done, null, ct);
        else if (message.DeliveryStatus == DeliveryStatus.Failed)
            await MoveAsync(db, tenantId, step, failed,
                message.ProviderFailureCode is { Length: > 0 and <= 8 } c && c.All(char.IsAsciiDigit) ? "test-send-failed:" + c : "test-send-failed", ct);
    }

    /// <summary>
    /// Final fix wave (F6): finishes a pending webhook key promotion (<see cref="WebhookPromotion.FinishAsync"/>): reads the URL the provider holds
    /// (Twilio: the unit's messaging service with its subaccount credentials; SendGrid: the group's event webhook with the parent key
    /// <c>on-behalf-of</c> its subuser) and promotes the staged key when the provider carries it.
    /// </summary>
    private async Task PromotionAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (_routes is null)
        {
            LogPolled(_logger, tenantId, step.Id, "routes-not-configured");
            return;
        }
        WebhookPromotion.Outcome outcome;
        if (step.Track == OnboardingTrack.SmsBrand)
        {
            // Plan 5 Task 8: a dealer-owned unit's account is its own accountSid (verified), a platform unit's its subaccount.
            if (await TwilioProvisioning.UnitConnectionAsync(db, step.RooftopId, ct) is not { } connection
                || TwilioProvisioning.ConfigValue(connection, TwilioConnectionConfig.AccountMember(connection.Ownership)) is not { Length: > 0 } account
                || connection.SecretVersion < 1
                || (TwilioProvisioning.ConfigValue(connection, "messagingServiceSid") ?? step.ProviderRef) is not { Length: > 0 } service)
            {
                LogPolled(_logger, tenantId, step.Id, "connection-missing");
                return;
            }
            var credentials = await Secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
            TwilioAuth auth;
            if (connection.Ownership == ConnectionOwnership.Dealer)
            {
                if (TwilioAdoption.DealerAccount(connection, credentials) is not { } dealer)
                {
                    LogPolled(_logger, tenantId, step.Id, "connection-missing");
                    return;
                }
                auth = dealer.Auth;
            }
            else
            {
                if (string.IsNullOrEmpty(credentials.TwilioAuthToken))
                    return;
                auth = new TwilioAuth(account, credentials.TwilioAuthToken);
            }
            outcome = await WebhookPromotion.FinishAsync(db, Onboarding, _routes.Value, tenantId, step.Track, step.RooftopId, step.Step, connection.Id,
                ProviderKind.Twilio,
                async c => await _client.GetAsync(TwilioApiHost.Messaging, auth, $"/v1/Services/{Uri.EscapeDataString(service)}", c) is TwilioCallResult.Ok ok
                    ? (true, TwilioProvisioningClient.Text(ok.Body, "inbound_request_url")) : (false, null),
                _retiredGrace, _time.GetUtcNow().UtcDateTime, Actor, ct);
        }
        else
        {
            if (_sendGrid is null)
            {
                LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ParentNotConfigured);
                return;
            }
            if (await SendGridProvisioning.GroupConnectionAsync(db, ct) is not { } connection)
            {
                LogPolled(_logger, tenantId, step.Id, "connection-missing");
                return;
            }
            // Plan 5 Task 9: a dealer's own account is read with its own key, no on-behalf-of (its webhook by id); a platform subuser with the
            // parent key on-behalf-of it.
            string key;
            string? onBehalfOf;
            string path;
            if (connection.Ownership == ConnectionOwnership.Dealer)
            {
                if (await DealerKeyAsync(tenantId, connection, ct) is not { } dealerKey
                    || SendGridAdoption.ConfigValue(connection, SendGridAdoption.WebhookIdMember) is not { Length: > 0 } webhookId)
                {
                    LogPolled(_logger, tenantId, step.Id, "connection-missing");
                    return;
                }
                (key, onBehalfOf, path) = (dealerKey, null, SendGridAdoption.WebhookPath(webhookId));
            }
            else
            {
                if (_sendGridParentKey is null)
                {
                    LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ParentNotConfigured);
                    return;
                }
                if (SendGridProvisioning.Config(connection) is not { Subuser: { } subuser })
                {
                    LogPolled(_logger, tenantId, step.Id, "connection-missing");
                    return;
                }
                (key, onBehalfOf, path) = (_sendGridParentKey, subuser, SendGridProvisioning.EventSettingsPath);
            }
            var sendGrid = _sendGrid;
            outcome = await WebhookPromotion.FinishAsync(db, Onboarding, _routes.Value, tenantId, step.Track, step.RooftopId, step.Step, connection.Id,
                ProviderKind.SendGrid,
                async c => await sendGrid.GetAsync(key, onBehalfOf, path, c) is SendGridCallResult.Ok ok
                    ? (true, SendGridProvisioningClient.Text(ok.Body, "url")) : (false, null),
                _retiredGrace, _time.GetUtcNow().UtcDateTime, Actor, ct);
            // Review fix round 1: a dealer's connect action whose key promotion was left pending had already done everything at SendGrid
            // (webhook signed, its key stored, URL and events set); with the key promoted, its record is completed as the connect action would
            // have: both connect steps Done together, adopted (FinishAsync keeps the adopted marker; it only removes the pending one).
            if (outcome == WebhookPromotion.Outcome.Promoted && connection.Ownership == ConnectionOwnership.Dealer && !await SendGridAdoption.ConnectedAsync(db, ct)
                && SendGridAdoption.VerifiedAccountRef(connection) is { } accountRef
                && SendGridAdoption.ConfigValue(connection, SendGridAdoption.WebhookIdMember) is { Length: > 0 } recordedId)
            {
                var marked = await Onboarding.MarkAdoptedAsync(db, tenantId, OnboardingTrack.EmailGroup, null, OnboardingService.AdoptedEmailSteps,
                    new Dictionary<string, string?> { [OnboardingSteps.Subuser] = accountRef, [OnboardingSteps.Subdomain] = recordedId }, Actor, ct);
                LogPolled(_logger, tenantId, step.Id, marked is OnboardingWriteResult.Ok ? "connect-recorded" : "connect-record-refused:" + marked.GetType().Name);
            }
        }
        LogPolled(_logger, tenantId, step.Id, "webhook-promotion:" + outcome);
    }

    /// <summary>
    /// Plan 5 Task 8: re-checks an adopted (dealer-owned) unit's messaging service with the dealer's own credentials, and only that: the service
    /// still exists (else the step ActionRequired <see cref="TwilioAdoption.AdoptedServiceMissing"/>), still carries our webhook URLs (else
    /// ActionRequired <see cref="TwilioAdoption.WebhooksChanged"/>); both take the channel out of Live, as a failed managed step does. Then its
    /// campaign is still <c>VERIFIED</c>: otherwise the <c>campaign</c> step keeps Done and records <see cref="TwilioAdoption.CampaignNotApproved"/>
    /// as its LastError (cleared again once approved). Reads only: nothing in the dealer's account is changed. Twilio unavailable leaves everything
    /// as it is.
    /// <para>
    /// Final review B1/B5, as the SendGrid check does: a refused key does not move the step. A 401 marks the connection AuthFailed (which stops
    /// sends) and records <see cref="TwilioProvisioning.AuthFailedCode"/> on the step, which stays Done; a 403 records
    /// <see cref="TwilioAdoption.ForbiddenCode"/> only (the channel stays Live). Both clear by themselves when a later check passes (after a 401,
    /// once a verified key PUT has made the connection Active again). When the connection stores an API key pair, the service is read with the
    /// key pair and the auth token is checked too (<c>GET Accounts/{sid}.json</c> with the account SID and token, as key verification does):
    /// Twilio signs inbound texts and status callbacks with the token, so a rotated token must be noticed although sends still work.
    /// </para>
    /// </summary>
    private async Task AdoptedServiceAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (await TwilioProvisioning.UnitConnectionAsync(db, step.RooftopId, ct) is not { Ownership: ConnectionOwnership.Dealer, SecretVersion: > 0 } connection)
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        var credentials = await Secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
        if (TwilioAdoption.DealerAccount(connection, credentials) is not { } dealer)
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        var service = Uri.EscapeDataString(step.ProviderRef!);
        var read = await _client.GetAsync(TwilioApiHost.Messaging, dealer.Auth, $"/v1/Services/{service}", ct);
        switch (read)
        {
            case TwilioCallResult.NotFound:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, TwilioAdoption.AdoptedServiceMissing, ct);
                return;
            case TwilioCallResult.AuthFailed or TwilioCallResult.Rejected { Status: 403 }:
                await TwilioRefusedAsync(db, tenantId, step, connection.Id, read is TwilioCallResult.AuthFailed, ct);
                return;
            case not TwilioCallResult.Ok:
                LogPolled(_logger, tenantId, step.Id, TwilioProvisioning.ProviderUnavailableCode);
                return;
        }
        // Final review B5: with a key pair, the sends and the read above never use the auth token; the webhooks are signed with it.
        if (dealer.Auth.User != dealer.AccountSid && !string.IsNullOrEmpty(credentials.TwilioAuthToken))
        {
            var token = await _client.GetAsync(TwilioApiHost.Api, new TwilioAuth(dealer.AccountSid, credentials.TwilioAuthToken),
                $"/2010-04-01/Accounts/{Uri.EscapeDataString(dealer.AccountSid)}.json", ct);
            switch (token)
            {
                case TwilioCallResult.AuthFailed or TwilioCallResult.Rejected { Status: 403 }:
                    await TwilioRefusedAsync(db, tenantId, step, connection.Id, token is TwilioCallResult.AuthFailed, ct);
                    return;
                case not TwilioCallResult.Ok:
                    LogPolled(_logger, tenantId, step.Id, TwilioProvisioning.ProviderUnavailableCode);
                    return;
            }
        }
        var body = ((TwilioCallResult.Ok)read).Body;
        if (_webhooksBaseUrl is null || _routes is null)
            LogPolled(_logger, tenantId, step.Id, "webhooks-not-checked");
        else if (!TwilioAdoption.CarriesOurWebhooks(_webhooksBaseUrl, await _routes.Value.GetActiveKeyAsync(tenantId, connection.Id, ct),
                     TwilioProvisioningClient.Text(body, "inbound_request_url"), TwilioProvisioningClient.Text(body, "status_callback"))
                 || TwilioProvisioningClient.Flag(body, "use_inbound_webhook_on_number"))
        {
            await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, TwilioAdoption.WebhooksChanged, ct);
            return;
        }
        // In place: an error this check recorded earlier (401, 403) clears by itself.
        if (step.LastError is TwilioProvisioning.AuthFailedCode or TwilioAdoption.ForbiddenCode)
        {
            await Onboarding.SetStepConfigAsync(db, tenantId, step.Track, step.RooftopId, step.Step, json => json,
                error => error is TwilioProvisioning.AuthFailedCode or TwilioAdoption.ForbiddenCode ? null : error, Actor, ct);
            LogPolled(_logger, tenantId, step.Id, "service-in-place:error-cleared");
        }

        var campaignStep = await db.Set<MessagingOnboarding>().AsNoTracking()
            .SingleOrDefaultAsync(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == step.RooftopId && o.Step == OnboardingSteps.Campaign, ct);
        if ((TwilioProvisioning.ConfigValue(connection, "campaignSid") ?? campaignStep?.ProviderRef) is not { Length: > 0 } campaignSid || campaignStep is null)
            return;
        var campaign = await _client.GetAsync(TwilioApiHost.Messaging, dealer.Auth, $"/v1/Services/{service}/Compliance/Usa2p/{Uri.EscapeDataString(campaignSid)}", ct);
        if (campaign is not (TwilioCallResult.Ok or TwilioCallResult.NotFound))
        {
            LogPolled(_logger, tenantId, step.Id, TwilioProvisioning.ProviderUnavailableCode);
            return;
        }
        var approved = campaign is TwilioCallResult.Ok ok && TwilioProvisioningClient.Text(ok.Body, "campaign_status") == "VERIFIED";
        var result = await Onboarding.SetStepConfigAsync(db, tenantId, OnboardingTrack.SmsBrand, step.RooftopId, OnboardingSteps.Campaign, json => json,
            error => approved ? (error == TwilioAdoption.CampaignNotApproved ? null : error) : TwilioAdoption.CampaignNotApproved, Actor, ct);
        LogPolled(_logger, tenantId, campaignStep.Id, result is OnboardingWriteResult.Ok ? (approved ? "campaign-verified" : TwilioAdoption.CampaignNotApproved)
            : "refused:" + result.GetType().Name);
    }

    /// <summary>
    /// Final review B1: Twilio refused the dealer's credentials on a read-only check. The step stays where it is (Done) with the code as its
    /// LastError: <see cref="TwilioProvisioning.AuthFailedCode"/> for a 401, which also marks the connection AuthFailed so sends stop with that
    /// reason; <see cref="TwilioAdoption.ForbiddenCode"/> for a 403 (it can be a scope or a passing refusal), which changes nothing else.
    /// </summary>
    private async Task TwilioRefusedAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, Guid connectionId, bool unauthorized, CancellationToken ct)
    {
        var code = unauthorized ? TwilioProvisioning.AuthFailedCode : TwilioAdoption.ForbiddenCode;
        if (unauthorized)
            await Connections.MarkAuthFailedAsync(db, connectionId, TwilioProvisioning.AuthFailedCode, ct);
        var result = await Onboarding.SetStepConfigAsync(db, tenantId, step.Track, step.RooftopId, step.Step, json => json, _ => code, Actor, ct);
        LogPolled(_logger, tenantId, step.Id, result is OnboardingWriteResult.Ok ? code : "refused:" + result.GetType().Name);
    }

    /// <summary>A dealer-owned SendGrid connection's own key (verified for its account), or null.</summary>
    private async Task<string?> DealerKeyAsync(Guid tenantId, ProviderConnection connection, CancellationToken ct)
    {
        if (connection is not { Ownership: ConnectionOwnership.Dealer, SecretVersion: > 0 } || SendGridAdoption.VerifiedAccountRef(connection) is null)
            return null;
        var credentials = await Secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
        return string.IsNullOrEmpty(credentials.SendGridApiKey) ? null : credentials.SendGridApiKey;
    }

    /// <summary>
    /// Plan 5 Task 9: re-checks a dealer-owned email channel's event webhook in the dealer's own account, with the dealer's own key and no
    /// <c>on-behalf-of</c>, and only that: it still exists, is enabled on our active route key's URL with the CRM's events
    /// (<see cref="SendGridAdoption.IsInPlace"/>), and is signed with the verification key the connection stores. Otherwise the step becomes
    /// ActionRequired <see cref="SendGridAdoption.WebhooksChanged"/>, which takes the channel out of Live. A refused key keeps the step Done and
    /// records a code (<see cref="RefusedAsync"/>): <c>sendgrid-auth-failed</c> for a 401 (the connection is marked AuthFailed),
    /// <c>sendgrid-forbidden</c> for a 403; both clear when a later check passes. SendGrid unavailable leaves everything as it is. Reads only:
    /// nothing in the dealer's account is changed.
    /// </summary>
    private async Task AdoptedWebhookAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, CancellationToken ct)
    {
        if (_sendGrid is null || _webhooksBaseUrl is null || _routes is null)
        {
            LogPolled(_logger, tenantId, step.Id, "webhooks-not-checked");
            return;
        }
        if (await SendGridProvisioning.GroupConnectionAsync(db, ct) is not { Ownership: ConnectionOwnership.Dealer } connection
            || await DealerKeyAsync(tenantId, connection, ct) is not { } key)
        {
            LogPolled(_logger, tenantId, step.Id, "connection-missing");
            return;
        }
        var webhookId = SendGridAdoption.ConfigValue(connection, SendGridAdoption.WebhookIdMember) ?? step.ProviderRef!;
        var read = await _sendGrid.GetAsync(key, null, SendGridAdoption.WebhookPath(webhookId), ct);
        switch (read)
        {
            case SendGridCallResult.NotFound:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, SendGridAdoption.WebhooksChanged, ct);
                return;
            case SendGridCallResult.AuthFailed failed:
                await RefusedAsync(db, tenantId, step, connection.Id, failed, ct);
                return;
            case not SendGridCallResult.Ok:
                LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ProviderUnavailableCode);
                return;
        }
        var activeKey = await _routes.Value.GetActiveKeyAsync(tenantId, connection.Id, ct);
        if (activeKey is null || !SendGridAdoption.IsInPlace(((SendGridCallResult.Ok)read).Body, _webhooksBaseUrl + SendGridEmailProvider.EventsPath(activeKey)))
        {
            await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, SendGridAdoption.WebhooksChanged, ct);
            return;
        }
        var signed = await _sendGrid.GetAsync(key, null, SendGridAdoption.SignedPath(webhookId), ct);
        switch (signed)
        {
            case SendGridCallResult.Ok ok when SendGridProvisioningClient.Text(ok.Body, "public_key")?.Trim() is { Length: > 0 } publicKey
                                               && publicKey == SendGridProvisioning.Config(connection)?.EventWebhookPublicKey:
                // In place: an error this check recorded earlier (403, 401) clears by itself.
                if (step.LastError is SendGridAdoption.ForbiddenCode or SendGridAdoption.AuthFailedCode)
                {
                    await Onboarding.SetStepConfigAsync(db, tenantId, step.Track, step.RooftopId, step.Step, json => json,
                        error => error is SendGridAdoption.ForbiddenCode or SendGridAdoption.AuthFailedCode ? null : error, Actor, ct);
                    LogPolled(_logger, tenantId, step.Id, "webhook-in-place:error-cleared");
                    return;
                }
                LogPolled(_logger, tenantId, step.Id, "webhook-in-place");
                return;
            case SendGridCallResult.Ok or SendGridCallResult.NotFound:
                await MoveAsync(db, tenantId, step, OnboardingStepStatus.ActionRequired, SendGridAdoption.WebhooksChanged, ct);
                return;
            case SendGridCallResult.AuthFailed failed:
                await RefusedAsync(db, tenantId, step, connection.Id, failed, ct);
                return;
            default:
                LogPolled(_logger, tenantId, step.Id, SendGridProvisioning.ProviderUnavailableCode);
                return;
        }
    }

    /// <summary>
    /// Review fix round 1: SendGrid refused the dealer's key on a read-only check. The step stays where it is (a single refusal does not take the
    /// channel out of Live) with the code as its LastError: <c>sendgrid-forbidden</c> for a 403 (it can be a scope or a passing refusal);
    /// <c>sendgrid-auth-failed</c> for a 401, which also marks the connection AuthFailed so sends stop with that reason.
    /// </summary>
    private async Task RefusedAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, Guid connectionId, SendGridCallResult.AuthFailed failed, CancellationToken ct)
    {
        var code = failed.Status == 401 ? SendGridAdoption.AuthFailedCode : SendGridAdoption.ForbiddenCode;
        if (failed.Status == 401)
            await Connections.MarkAuthFailedAsync(db, connectionId, SendGridAdoption.AuthFailedCode, ct);
        var result = await Onboarding.SetStepConfigAsync(db, tenantId, step.Track, step.RooftopId, step.Step, json => json, _ => code, Actor, ct);
        LogPolled(_logger, tenantId, step.Id, result is OnboardingWriteResult.Ok ? code : "refused:" + result.GetType().Name);
    }

    private async Task MoveAsync(PlatformDbContext db, Guid tenantId, MessagingOnboarding step, OnboardingStepStatus status, string? code, CancellationToken ct)
    {
        var result = await Onboarding.SetAsync(db, tenantId, step.Track, step.RooftopId, step.Step, status, null, code, Actor, ct);
        LogPolled(_logger, tenantId, step.Id, result is OnboardingWriteResult.Ok ? status.ToString() + (code is null ? "" : " " + code) : "refused:" + result.GetType().Name);
    }

    /// <summary><paramref name="prefix"/>, plus <c>:{code}</c> when the body's first error carries a numeric code (never the error's text).</summary>
    internal static string WithCode(string prefix, JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var error in errors.EnumerateArray())
            {
                foreach (var name in new[] { "error_code", "code" })
                {
                    if (error.ValueKind == JsonValueKind.Object && error.TryGetProperty(name, out var value))
                    {
                        var text = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                        if (text is { Length: > 0 and <= 8 } && text.All(char.IsAsciiDigit))
                            return prefix + ":" + text;
                    }
                }
                break;
            }
        }
        return prefix;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: onboarding step {StepId} could not be reconciled ({ExceptionType}); left for the next run.")]
    private static partial void LogStepFailed(ILogger logger, Guid tenantId, Guid stepId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: onboarding step {StepId} reconciled: {Outcome}.")]
    private static partial void LogPolled(ILogger logger, Guid tenantId, Guid stepId, string outcome);
}
