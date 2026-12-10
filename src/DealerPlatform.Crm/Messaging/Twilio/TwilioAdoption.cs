using System.Data;
using System.Text.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Platform;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Twilio;

/// <summary>
/// One number of a dealer's messaging service: its Twilio SID and its E.164 form (null when Twilio's value is not a phone number).
/// <see cref="AssignedRooftopId"/> (staff console Task 14): the store of this dealer that already sends from the number (a sender that is not
/// Disabled with that address), null when none does. Only ever one of this dealer's own stores.
/// </summary>
public sealed record AdoptionNumber(string Sid, string? E164, Guid? AssignedRooftopId = null);

/// <summary>
/// One messaging service of a dealer's own Twilio account, as <see cref="TwilioAdoption.ListAsync"/> shows it. <see cref="CampaignStatus"/> is
/// the service's US A2P campaign status (<c>VERIFIED</c> means approved), null when the service has no campaign. <see cref="NumbersTruncated"/>
/// says the service has more numbers than were read (<see cref="TwilioAdoption.MaxNumbersPerService"/>). <see cref="Adopted"/>: this is the
/// service the unit's connection already adopted. The service's webhooks are shown by host name only (<see cref="InboundRequestHost"/>,
/// <see cref="StatusCallbackHost"/>; null when the URL is empty), never the URL: another system's URL can carry its token.
/// <see cref="InboundIsOurs"/> / <see cref="StatusIsOurs"/>: the URL is on the platform's own webhook host.
/// </summary>
public sealed record AdoptionService(
    string Sid, string? FriendlyName, string? CampaignSid, string? CampaignStatus, IReadOnlyList<AdoptionNumber> Numbers, bool NumbersTruncated,
    string? InboundRequestHost, bool InboundIsOurs, string? StatusCallbackHost, bool StatusIsOurs, bool UseInboundWebhookOnNumber, bool Adopted);

/// <summary>
/// What a dealer's account offers for adoption: its messaging services (<see cref="Truncated"/> when it has more than
/// <see cref="TwilioAdoption.MaxServices"/>, or a service more numbers than were read), or the <see cref="Problem"/> that stopped the listing.
/// </summary>
public sealed record AdoptionCandidates(IReadOnlyList<AdoptionService> Services, bool Truncated, ProvisioningResult.Problem? Problem = null);

/// <summary>
/// Plan 5 Task 8: bring-your-own Twilio. A dealer-owned SMS channel (<c>sms.dealerOwnedAccount</c>) connects what the dealer's own account
/// already has, a messaging service with an approved US A2P campaign and its numbers, and <b>creates nothing</b>: no brand, campaign, messaging
/// service or number, no subaccount. The only change made in the dealer's account is the adopted service's inbound URL and status callback.
/// <list type="bullet">
/// <item>Every call reads the unit's dealer-owned connection (its <c>accountSid</c>, verified by Task 7: <c>verifiedAccountRef</c> equals it)
/// and its keys through <see cref="ConnectionSecretReader"/> (refused while an operator impersonates). Calls authenticate with the stored API
/// key pair when there is one, else the account SID and auth token, as the send adapter chooses (<see cref="DealerAccount"/>); Twilio signs
/// callbacks with the auth token, which the webhook endpoints check.</item>
/// <item>Every call holds the tenant's SMS provisioning lock (<see cref="TwilioProvisioning.LockResource"/>), as the managed actions and the
/// reconciler do, and opens only short transactions, never across a provider call.</item>
/// <item>Lists are read page by page up to a cap (<see cref="MaxServices"/>, <see cref="MaxNumbersPerService"/>), reporting truncation.</item>
/// <item>Logs, audit rows and problems carry ids and reason codes only: never a phone number, a credential or a webhook URL (a third party's
/// URL can carry its token; <c>webhooks-would-be-replaced</c> names host names only).</item>
/// </list>
/// Stateless (a singleton).
/// </summary>
public sealed partial class TwilioAdoption(
    TwilioProvisioningClient client, TwilioProvisioning provisioning, ProviderConnectionService connections, ProviderWebhookRouteService routes,
    ConnectionSecretReader secrets, OnboardingService onboarding, IConfiguration configuration, TimeProvider time, ILogger<TwilioAdoption> logger)
{
    /// <summary>The most messaging services <see cref="ListAsync"/> reads from a dealer's account.</summary>
    public const int MaxServices = 200;

    /// <summary>The most numbers read per messaging service.</summary>
    public const int MaxNumbersPerService = 400;

    private const int PageSize = 100;

    public const string NotDealerOwned = "not-dealer-owned";
    public const string ConnectionMissing = "dealer-connection-missing";
    public const string KeysNotVerified = "dealer-keys-not-verified";
    public const string ServiceNotFound = "service-not-found";
    public const string CampaignNotApproved = "campaign-not-approved";
    public const string NoNumbers = "no-numbers";
    public const string InboundWebhookOnNumber = "inbound-webhook-on-number";
    public const string InboundMethodNotPost = "inbound-method-not-post";
    public const string WebhooksWouldBeReplaced = "webhooks-would-be-replaced";
    public const string ServiceAlreadyAdopted = "service-already-adopted";

    /// <summary>
    /// Final review B3 (ruling R15): the unit already has managed-era progress (its <c>messaging-service</c> step Done without the adopted
    /// marker): switching a live channel from platform-managed to the dealer's own account is refused (409) before any provider call, and needs
    /// engineering. Shared by <see cref="SendGrid.SendGridAdoption"/>.
    /// </summary>
    public const string ModeSwitchNotSupported = "mode-switch-not-supported";
    public const string NumberNotInService = "number-not-in-service";
    public const string NumberOfAnotherRooftop = "number-assigned-to-another-rooftop";

    /// <summary>Reconciler drift codes (<see cref="OnboardingReconcilerJobHandler"/>).</summary>
    public const string AdoptedServiceMissing = "adopted-service-missing";

    public const string WebhooksChanged = "webhooks-changed";

    /// <summary>
    /// Final review B1: the reconciler's check of an adopted service was refused with 403 (a scope or a passing refusal). Recorded on the
    /// <c>messaging-service</c> step, which stays Done (the channel stays Live); cleared when a later check passes.
    /// </summary>
    public const string ForbiddenCode = "twilio-forbidden";

    // ---- shared with the reconciler ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A dealer-owned connection's account and the credentials to call Twilio with: the stored API key pair when there is one, else the account
    /// SID and auth token (the send adapter's choice, <see cref="TwilioClient"/>). Null unless the connection is dealer-owned, names its account
    /// and was verified for it (<c>verifiedAccountRef</c> equals <c>accountSid</c>), and the credentials can authenticate.
    /// </summary>
    public static (string AccountSid, TwilioAuth Auth)? DealerAccount(ProviderConnection connection, ProviderCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(credentials);
        if (connection.Ownership != ConnectionOwnership.Dealer || VerifiedAccountSid(connection) is not { } account)
            return null;
        if (credentials is { TwilioApiKeySid: { Length: > 0 } keySid, TwilioApiKeySecret: { Length: > 0 } keySecret })
            return (account, new TwilioAuth(keySid, keySecret));
        return string.IsNullOrEmpty(credentials.TwilioAuthToken) ? null : (account, new TwilioAuth(account, credentials.TwilioAuthToken));
    }

    /// <summary>The connection's <c>accountSid</c> when it is well formed and verified (<c>verifiedAccountRef</c>), else null.</summary>
    private static string? VerifiedAccountSid(ProviderConnection connection) =>
        TwilioProvisioning.ConfigValue(connection, "accountSid") is { Length: > 0 and <= TwilioConnectionConfig.MaxSidLength } account
        && account.All(char.IsAsciiLetterOrDigit) && TwilioProvisioning.ConfigValue(connection, "verifiedAccountRef") == account
            ? account
            : null;

    /// <summary>Whether the service's URLs are the route-keyed webhooks of <paramref name="routeKey"/> on our host (the fragment ignored).</summary>
    public static bool CarriesOurWebhooks(string baseUrl, string? routeKey, string? inboundUrl, string? statusUrl) =>
        routeKey is not null
        && TwilioSmsProvider.WithoutFragment(inboundUrl) == baseUrl + TwilioSmsProvider.InboundPath(routeKey)
        && TwilioSmsProvider.WithoutFragment(statusUrl) == baseUrl + TwilioSmsProvider.StatusPath(routeKey);

    // ---- list -------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The messaging services of the unit's dealer account (null rooftop: the group's connection), each with its campaign status (from the
    /// service's US A2P compliance record), its numbers and its webhook hosts. Reads only, so it takes no provisioning lock and opens no
    /// transaction across the provider calls (only a 401 opens a short one, after the call, to mark the connection AuthFailed): a concurrent
    /// adoption at most makes the list slightly stale, and <see cref="AdoptServiceAsync"/> re-reads everything it relies on under the lock.
    /// </summary>
    public async Task<AdoptionCandidates> ListAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        static AdoptionCandidates Failed(ProvisioningResult.Problem problem) => new([], false, problem);
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return Failed(new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found"));
        if (!await provisioning.DealerOwnedAsync(db, tenantId, ct))
            return Failed(new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, NotDealerOwned));

        var baseUrl = MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]);
        var (unit, problem) = await UnitAsync(db, tenantId, rooftopId, ct);
        if (unit is null)
            return Failed(problem!);

        var (listed, services, truncated) = await client.ListAsync(TwilioApiHost.Messaging, unit.Auth, $"/v1/Services?PageSize={PageSize}", "services", MaxServices, ct);
        if (listed is not TwilioCallResult.Ok)
            return Failed(await CallFailedAsync(db, tenantId, "adoption-list", unit, listed, ct));
        var adopted = TwilioProvisioning.ConfigValue(unit.Connection, "messagingServiceSid");
        var result = new List<AdoptionService>();
        foreach (var service in services)
        {
            if (Sid(service) is not { } sid)
                continue;
            var (campaignResult, campaign) = await CampaignAsync(unit.Auth, sid, ct);
            if (campaignResult is not TwilioCallResult.Ok)
                return Failed(await CallFailedAsync(db, tenantId, "adoption-list", unit, campaignResult, ct));
            var (numbersResult, numbers, numbersTruncated) = await NumbersAsync(unit.Auth, sid, ct);
            if (numbersResult is not TwilioCallResult.Ok)
                return Failed(await CallFailedAsync(db, tenantId, "adoption-list", unit, numbersResult, ct));
            truncated |= numbersTruncated;
            var (inboundHost, inboundOurs) = HostOf(TwilioProvisioningClient.Text(service, "inbound_request_url"), baseUrl);
            var (statusHost, statusOurs) = HostOf(TwilioProvisioningClient.Text(service, "status_callback"), baseUrl);
            result.Add(new AdoptionService(sid, TwilioProvisioningClient.Text(service, "friendly_name"),
                campaign is { } c ? Sid(c) : null, campaign is { } s ? TwilioProvisioningClient.Text(s, "campaign_status") : null, numbers, numbersTruncated,
                inboundHost, inboundOurs, statusHost, statusOurs, TwilioProvisioningClient.Flag(service, "use_inbound_webhook_on_number"), sid == adopted));
        }

        // Staff console Task 14: which of this dealer's stores already sends from each number. The tenant's own senders only (filtered by
        // tenant explicitly, on top of the context's tenant scope), read once and matched in memory (a long number list never becomes a
        // long IN list).
        var holders = (await db.Set<ProviderSender>().AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.Channel == ProviderChannel.Sms && x.Status != ProviderSenderStatus.Disabled)
                .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => new { x.Address, x.RooftopId }).ToListAsync(ct))
            .GroupBy(x => x.Address, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().RooftopId, StringComparer.Ordinal);
        if (holders.Count > 0)
            result = result.Select(service => service with
            {
                Numbers = service.Numbers.Select(n => n.E164 is { } e164 && holders.TryGetValue(e164, out var rooftop) ? n with { AssignedRooftopId = rooftop } : n).ToList(),
            }).ToList();
        return new AdoptionCandidates(result, truncated);
    }

    // ---- adopt the service ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adopts <paramref name="messagingServiceSid"/> of the unit's dealer account. Refused (409, nothing changed anywhere) when the service is not
    /// the account's (<c>service-not-found</c>), routes inbound texts by each number's webhook (<c>inbound-webhook-on-number</c>: the dealer turns
    /// that off), its campaign is not <c>VERIFIED</c> (<c>campaign-not-approved</c>), it has no numbers (<c>no-numbers</c>), another service was
    /// already adopted (<c>service-already-adopted</c>), the unit has managed-era progress (<c>mode-switch-not-supported</c>, final review B3:
    /// checked first, before any provider call), or it carries webhook URLs of another host, or (final review B4) of our host but not this
    /// connection's route key, and <paramref name="replaceWebhooks"/> is false (<c>webhooks-would-be-replaced</c>, naming the hosts only). Otherwise a webhook route key is staged, the service's inbound URL and status
    /// callback are set to it (with Twilio's connection overrides, as the managed path does), the key is promoted once Twilio confirms, and, in
    /// one transaction, the connection records <c>messagingServiceSid</c> and <c>campaignSid</c> and the <c>SmsBrand</c> steps
    /// <c>business-profile</c>, <c>brand</c>, <c>campaign</c> and <c>messaging-service</c> become Done, marked adopted
    /// (<see cref="OnboardingService.MarkAdoptedAsync"/>); the reconciler is scheduled to watch for drift. A failed URL update promotes nothing and
    /// marks nothing Done. Repeating it when everything is in place changes nothing (Ok).
    /// </summary>
    public async Task<ProvisioningResult> AdoptServiceAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string messagingServiceSid, bool replaceWebhooks, string actor, CancellationToken ct)
    {
        const string action = "adopt-service";
        if (!IsSid(messagingServiceSid))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "messagingServiceSid");
        var serviceSid = messagingServiceSid.Trim();
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
        if (!await provisioning.DealerOwnedAsync(db, tenantId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, NotDealerOwned);
        if (MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]) is not { } baseUrl)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotConfigured, TwilioProvisioning.WebhooksNotConfigured);

        await using var held = await TwilioProvisioning.LockAsync(db, tenantId, ct);
        if (held is null)
            return TwilioProvisioning.Busy();
        // Final review B3: a managed-era messaging service (Done, not adopted) means the channel was platform-managed; adopting now would count
        // that progress as the dealer's. Refused before any provider call.
        if (await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(
                o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId && o.Step == OnboardingSteps.MessagingService, ct) is
            { Status: OnboardingStepStatus.Done } managedStep && !OnboardingService.IsAdopted(managedStep.ConfigJson))
            return Refused(tenantId, action, ModeSwitchNotSupported);
        var (unit, problem) = await UnitAsync(db, tenantId, rooftopId, ct);
        if (unit is null)
            return problem!;
        var recorded = TwilioProvisioning.ConfigValue(unit.Connection, "messagingServiceSid");
        if (recorded is not null && recorded != serviceSid)
            return Refused(tenantId, action, ServiceAlreadyAdopted);

        // Read, and check, everything before anything is written.
        var servicePath = $"/v1/Services/{Uri.EscapeDataString(serviceSid)}";
        var read = await client.GetAsync(TwilioApiHost.Messaging, unit.Auth, servicePath, ct);
        if (read is TwilioCallResult.NotFound)
            return Refused(tenantId, action, ServiceNotFound);
        if (read is not TwilioCallResult.Ok serviceOk)
            return await CallFailedAsync(db, tenantId, action, unit, read, ct);
        var service = serviceOk.Body;
        if (TwilioProvisioningClient.Text(service, "account_sid") is { } owner && owner != unit.AccountSid)
            return Refused(tenantId, action, ServiceNotFound);
        if (TwilioProvisioningClient.Flag(service, "use_inbound_webhook_on_number"))
            return Refused(tenantId, action, InboundWebhookOnNumber);
        if (TwilioProvisioningClient.Text(service, "inbound_method") is { Length: > 0 } method && !string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase))
            return Refused(tenantId, action, InboundMethodNotPost);
        var (campaignResult, campaign) = await CampaignAsync(unit.Auth, serviceSid, ct);
        if (campaignResult is not TwilioCallResult.Ok)
            return await CallFailedAsync(db, tenantId, action, unit, campaignResult, ct);
        if (campaign is not { } approved || TwilioProvisioningClient.Text(approved, "campaign_status") != "VERIFIED" || Sid(approved) is not { } campaignSid)
            return Refused(tenantId, action, CampaignNotApproved);
        var (numbersResult, numbers, _) = await NumbersAsync(unit.Auth, serviceSid, ct);
        if (numbersResult is not TwilioCallResult.Ok)
            return await CallFailedAsync(db, tenantId, action, unit, numbersResult, ct);
        if (numbers.Count == 0)
            return Refused(tenantId, action, NoNumbers);
        var brandSid = TwilioProvisioningClient.Text(approved, "brand_registration_sid") is { } b && IsSid(b) ? b : null;

        var inbound = Blank(TwilioProvisioningClient.Text(service, "inbound_request_url"));
        var status = Blank(TwilioProvisioningClient.Text(service, "status_callback"));
        var activeKey = await routes.GetActiveKeyAsync(tenantId, unit.Connection.Id, ct);
        var urlsCurrent = CarriesOurWebhooks(baseUrl, activeKey, inbound, status);
        var steps = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId).ToListAsync(ct);
        var serviceStep = steps.FirstOrDefault(o => o.Step == OnboardingSteps.MessagingService);
        var recordCurrent = recorded == serviceSid && TwilioProvisioning.ConfigValue(unit.Connection, "campaignSid") == campaignSid
                            && OnboardingService.AdoptedSteps.All(step => steps.Any(o => o.Step == step && o.Status == OnboardingStepStatus.Done
                                                                                          && OnboardingService.IsAdopted(o.ConfigJson) && o.LastError is null))
                            && serviceStep?.ProviderRef == serviceSid
                            && steps.First(o => o.Step == OnboardingSteps.Campaign).ProviderRef == campaignSid;
        if (urlsCurrent && recordCurrent)
            return new ProvisioningResult.Ok(View(action, rooftopId, serviceStep!, unit.Connection.Id));

        if (!urlsCurrent)
        {
            // Final review B4: a URL on our host whose route key is not this connection's belongs to another DealerDynamo connection (another
            // tenant or brand unit holding keys to this account): replacing it needs consent too. Host names only.
            var replaced = new List<string>();
            foreach (var url in new[] { inbound, status })
                if ((ForeignHost(url, baseUrl) ?? await AnotherConnectionsHostAsync(db, url, baseUrl, activeKey, unit.Connection.Id, "twilio",
                        ProviderWebhookRouteService.RetiredGrace(configuration), ct)) is { } host)
                    replaced.Add(host);
            var foreign = replaced.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (foreign.Count > 0 && !replaceWebhooks)
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhooksWouldBeReplaced,
                    Detail: "The messaging service already sends its webhooks to " + string.Join(", ", foreign)
                            + ". Adopting it replaces them; send replaceWebhooks: true to go ahead.");
            if (await SetWebhooksAsync(db, tenantId, rooftopId, unit, serviceSid, servicePath, baseUrl, serviceStep, actor, ct) is { } failed)
                return failed;
        }

        var stepRefs = new Dictionary<string, string?>
        {
            [OnboardingSteps.Brand] = brandSid,
            [OnboardingSteps.Campaign] = campaignSid,
            [OnboardingSteps.MessagingService] = serviceSid,
        };
        db.ChangeTracker.Clear();
        Guid rowId;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await connections.SetConfigValuesAsync(db, unit.Connection.Id,
                new Dictionary<string, string> { ["messagingServiceSid"] = serviceSid, ["campaignSid"] = campaignSid }, ct);
            if (await onboarding.MarkAdoptedAsync(db, tenantId, rooftopId, stepRefs, actor, ct) is not OnboardingWriteResult.Ok marked)
                return Refused(tenantId, action, "step-refused");
            rowId = marked.RowId;
            await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
            await AuditAsync(db, rowId, action, rooftopId, actor, "adopted", ct);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        LogAdopted(logger, tenantId, action, rooftopId);
        var row = await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Id == rowId, ct);
        return new ProvisioningResult.Ok(View(action, rooftopId, row, unit.Connection.Id));
    }

    /// <summary>
    /// Stages a route key, sets the service's two URLs to it (and nothing else), and promotes the key once Twilio confirms. Null on success, else
    /// the problem: a failed update promotes nothing (the staged key ages out; Twilio and our active key stay as they were).
    /// </summary>
    private async Task<ProvisioningResult.Problem?> SetWebhooksAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, Unit unit, string serviceSid, string servicePath, string baseUrl, MessagingOnboarding? serviceStep,
        string actor, CancellationToken ct)
    {
        const string action = "adopt-service";
        (Guid Id, string Key) staged;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            staged = await routes.StageAsync(db, tenantId, unit.Connection.Id, ProviderKind.Twilio, ct);
            await tx.CommitAsync(ct);
        }
        var inboundUrl = baseUrl + TwilioSmsProvider.InboundPath(staged.Key) + TwilioSmsProvider.ConnectionOverrides;
        var statusUrl = baseUrl + TwilioSmsProvider.StatusPath(staged.Key) + TwilioSmsProvider.ConnectionOverrides;
        // The only write the platform ever makes in a dealer's account: these two URLs.
        var updated = await client.PostAsync(TwilioApiHost.Messaging, unit.Auth, servicePath,
            [new("InboundRequestUrl", inboundUrl), new("StatusCallback", statusUrl)], ct);
        if (updated is TwilioCallResult.Unknown)
        {
            // Maybe applied: a read of the service decides.
            var check = await client.GetAsync(TwilioApiHost.Messaging, unit.Auth, servicePath, ct);
            if (check is TwilioCallResult.Ok service
                && TwilioSmsProvider.WithoutFragment(TwilioProvisioningClient.Text(service.Body, "inbound_request_url")) == TwilioSmsProvider.WithoutFragment(inboundUrl)
                && TwilioSmsProvider.WithoutFragment(TwilioProvisioningClient.Text(service.Body, "status_callback")) == TwilioSmsProvider.WithoutFragment(statusUrl))
                updated = service;
        }
        if (updated is not TwilioCallResult.Ok)
            return await CallFailedAsync(db, tenantId, action, unit, updated, ct, actor);

        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await routes.PromoteAsync(db, tenantId, unit.Connection.Id, ProviderKind.Twilio, staged.Id, ct, ProviderWebhookRouteService.RetiredGrace(configuration));
            await tx.CommitAsync(ct);
            return null;
        }
        catch (SqlException e) when (e.Number == 50044)
        {
            // The staged key aged past the grace: nothing promoted; the next adoption stages a new one.
            db.ChangeTracker.Clear();
            LogRefused(logger, tenantId, action, WebhookPromotion.ExpiredCode);
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhookPromotion.ExpiredCode);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Twilio has the staged key's URLs (it routes for the grace): recorded for the reconciler (or the next adoption) to promote. The
            // step is not marked Done here (a Done step stays Done).
            db.ChangeTracker.Clear();
            LogRefused(logger, tenantId, action, WebhookPromotion.PendingCode + ":" + e.GetType().Name);
            var row = await WebhookPromotion.RecordPendingAsync(db, onboarding, tenantId, OnboardingTrack.SmsBrand, rooftopId, OnboardingSteps.MessagingService,
                serviceStep?.Status == OnboardingStepStatus.Done ? OnboardingStepStatus.Done : OnboardingStepStatus.ActionRequired, serviceSid, staged,
                time.GetUtcNow().UtcDateTime, actor, rowId => AuditAsync(db, rowId, action, rooftopId, actor, "failed:" + WebhookPromotion.PendingCode, ct), ct);
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhookPromotion.PendingCode,
                View: row is null ? null : View(action, rooftopId, row, unit.Connection.Id));
        }
    }

    // ---- adopt a number ---------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Makes <paramref name="phoneNumberSid"/>, a number of the rooftop's brand unit's adopted service, the rooftop's sender: refused while that
    /// service is not adopted (409 <c>onboarding-out-of-order</c>, <c>messaging-service</c>), when the number is not in the service
    /// (<c>number-not-in-service</c>), when it is another rooftop's sender (<c>number-assigned-to-another-rooftop</c>) or the rooftop already has
    /// <c>sms.numbersPerRooftop</c> senders. In one transaction: the <see cref="ProviderSender"/> (Active; the default when the rooftop has none),
    /// the rooftop's crm Sms <c>InboundAddress</c> and the rooftop's <c>number</c> step Done (ProviderRef the number SID). Nothing is bought or
    /// changed at Twilio. The rooftop's number again: Ok, nothing changed.
    /// </summary>
    public async Task<ProvisioningResult> AdoptNumberAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, string phoneNumberSid, string actor, CancellationToken ct)
    {
        const string action = "adopt-number";
        const OnboardingTrack track = OnboardingTrack.SmsRooftop;
        if (!IsSid(phoneNumberSid))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "phoneNumberSid");
        var numberSid = phoneNumberSid.Trim();
        if (!await RooftopExistsAsync(db, rooftopId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
        if (!await provisioning.DealerOwnedAsync(db, tenantId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, NotDealerOwned);

        await using var held = await TwilioProvisioning.LockAsync(db, tenantId, ct);
        if (held is null)
            return TwilioProvisioning.Busy();
        var brandUnit = await TwilioProvisioning.BrandUnitOfAsync(db, rooftopId, ct);
        var serviceStep = await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(
            o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == brandUnit && o.Step == OnboardingSteps.MessagingService, ct);
        if (serviceStep is not { Status: OnboardingStepStatus.Done } || !OnboardingService.IsAdopted(serviceStep.ConfigJson))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.MessagingService);
        var (unit, problem) = await UnitAsync(db, tenantId, brandUnit, ct);
        if (unit is null)
            return problem!;
        if (TwilioProvisioning.ConfigValue(unit.Connection, "messagingServiceSid") is not { Length: > 0 } serviceSid)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.MessagingService);

        var read = await client.GetAsync(TwilioApiHost.Messaging, unit.Auth,
            $"/v1/Services/{Uri.EscapeDataString(serviceSid)}/PhoneNumbers/{Uri.EscapeDataString(numberSid)}", ct);
        if (read is TwilioCallResult.NotFound)
            return Refused(tenantId, action, NumberNotInService);
        if (read is not TwilioCallResult.Ok numberOk)
            return await CallFailedAsync(db, tenantId, action, unit, read, ct);
        if (TwilioProvisioningClient.Text(numberOk.Body, "phone_number") is not { } raw || ContactPoints.NormalizePhone(raw) is not { } phone)
            return Refused(tenantId, action, NumberNotInService);

        var holders = await db.Set<ProviderSender>().AsNoTracking()
            .Where(s => s.Channel == ProviderChannel.Sms && s.Address == phone && s.Status != ProviderSenderStatus.Disabled).ToListAsync(ct);
        if (holders.FirstOrDefault(s => s.RooftopId == rooftopId && s.ConnectionId == unit.Connection.Id) is { } mine)
        {
            var current = await db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == OnboardingSteps.Number, ct);
            return new ProvisioningResult.Ok(new ProvisioningView(action, rooftopId, OnboardingSteps.Number, current?.Status.ToString(), current?.ProviderRef,
                current?.LastError, unit.Connection.Id, mine.Id, Number: phone));
        }
        if (holders.Count > 0)
            return Refused(tenantId, action, NumberOfAnotherRooftop);

        var limit = int.Parse(await EntitlementService.ValueAsync(db, tenantId, rooftopId, EntitlementKeys.SmsNumbersPerRooftop,
            EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct), System.Globalization.CultureInfo.InvariantCulture);
        if (await db.Set<ProviderSender>().AsNoTracking()
                .CountAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Sms && s.Status != ProviderSenderStatus.Disabled, ct) >= limit)
            return Refused(tenantId, action, "numbers-per-rooftop-exceeded");

        var senderId = Guid.NewGuid();
        Guid addressId;
        MessagingOnboarding? row;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var hasDefault = await db.Set<ProviderSender>().AnyAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Sms && s.IsDefault, ct);
            db.Add(new ProviderSender
            {
                Id = senderId, TenantId = tenantId, RooftopId = rooftopId, ConnectionId = unit.Connection.Id, Channel = ProviderChannel.Sms, Address = phone,
                IsDefault = !hasDefault, Status = ProviderSenderStatus.Active,
            });
            await db.SaveChangesAsync(ct);
            addressId = await TwilioProvisioning.AssignInboundAddressAsync(db, rooftopId, phone, ct);
            var stepDone = await db.Set<MessagingOnboarding>().AsNoTracking()
                .AnyAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == OnboardingSteps.Number && o.Status == OnboardingStepStatus.Done, ct);
            if (!stepDone && await onboarding.SetAsync(db, tenantId, track, rooftopId, OnboardingSteps.Number, OnboardingStepStatus.Done, numberSid, null, actor, ct)
                    is not OnboardingWriteResult.Ok)
                return Refused(tenantId, action, "step-refused");
            await AuditAsync(db, senderId, action, rooftopId, actor, "number", ct);
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (e.Number is 2601 or 2627)
        {
            // The number is some other rooftop's (or tenant's) inbound address: the whole transaction rolled back (XACT_ABORT).
            db.ChangeTracker.Clear();
            return Refused(tenantId, action, "number-already-assigned");
        }
        db.ChangeTracker.Clear();
        row = await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == OnboardingSteps.Number, ct);
        LogAdopted(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(new ProvisioningView(action, rooftopId, row.Step, row.Status.ToString(), row.ProviderRef, row.LastError,
            unit.Connection.Id, senderId, addressId, phone));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>The unit's dealer-owned connection, its verified account and the credentials to call with.</summary>
    private sealed record Unit(ProviderConnection Connection, string AccountSid, TwilioAuth Auth);

    private async Task<(Unit? Unit, ProvisioningResult.Problem? Problem)> UnitAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        if (await TwilioProvisioning.UnitConnectionAsync(db, rooftopId, ct) is not { Ownership: ConnectionOwnership.Dealer } connection)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, ConnectionMissing));
        if (connection.SecretVersion < 1 || VerifiedAccountSid(connection) is null)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, KeysNotVerified));
        ProviderCredentials credentials;
        try
        {
            credentials = await secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
        }
        catch (SecretAccessDeniedException)
        {
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Forbidden, "secret-access-denied"));
        }
        catch (ConnectionSecretNotFoundException)
        {
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, KeysNotVerified));
        }
        return DealerAccount(connection, credentials) is { } account
            ? (new Unit(connection, account.AccountSid, account.Auth), null)
            : (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, KeysNotVerified));
    }

    /// <summary>The service's US A2P campaign: the VERIFIED record when there is one, else the first; null when the service has none.</summary>
    private async Task<(TwilioCallResult Result, JsonElement? Campaign)> CampaignAsync(TwilioAuth auth, string serviceSid, CancellationToken ct)
    {
        var (result, items, _) = await client.ListAsync(TwilioApiHost.Messaging, auth,
            $"/v1/Services/{Uri.EscapeDataString(serviceSid)}/Compliance/Usa2p?PageSize=20", "compliance", 20, ct);
        if (result is not TwilioCallResult.Ok)
            return (result, null);
        JsonElement? chosen = items.Where(i => TwilioProvisioningClient.Text(i, "campaign_status") == "VERIFIED").Select(i => (JsonElement?)i).FirstOrDefault()
                              ?? items.Select(i => (JsonElement?)i).FirstOrDefault();
        return (result, chosen);
    }

    private async Task<(TwilioCallResult Result, IReadOnlyList<AdoptionNumber> Numbers, bool Truncated)> NumbersAsync(TwilioAuth auth, string serviceSid, CancellationToken ct)
    {
        var (result, items, truncated) = await client.ListAsync(TwilioApiHost.Messaging, auth,
            $"/v1/Services/{Uri.EscapeDataString(serviceSid)}/PhoneNumbers?PageSize={PageSize}", "phone_numbers", MaxNumbersPerService, ct);
        var numbers = items.Select(n => (Sid: Sid(n), Raw: TwilioProvisioningClient.Text(n, "phone_number"))).Where(n => n.Sid is not null)
            .Select(n => new AdoptionNumber(n.Sid!, n.Raw is null ? null : ContactPoints.NormalizePhone(n.Raw))).ToList();
        return (result, numbers, truncated);
    }

    /// <summary>
    /// A failed Twilio call as a problem (reason codes only). A 401 marks the dealer's connection AuthFailed (<see cref="TwilioProvisioning.AuthFailedCode"/>),
    /// as the managed path does. With <paramref name="auditActor"/> (a failed write) the <c>Ops:ProvisionSms</c> row records the outcome.
    /// </summary>
    private async Task<ProvisioningResult.Problem> CallFailedAsync(
        PlatformDbContext db, Guid tenantId, string action, Unit unit, TwilioCallResult result, CancellationToken ct, string? auditActor = null)
    {
        var (kind, code) = result switch
        {
            TwilioCallResult.AuthFailed => (ProvisioningProblemKind.ProviderAuthFailed, TwilioProvisioning.AuthFailedCode),
            TwilioCallResult.Rejected rejected => (ProvisioningProblemKind.ProviderRejected, TwilioProvisioningClient.ReasonCode(rejected)),
            TwilioCallResult.NotFound => (ProvisioningProblemKind.Conflict, ServiceNotFound),
            TwilioCallResult.Unknown => (ProvisioningProblemKind.ProviderUnknown, TwilioProvisioning.OutcomeUnknown),
            _ => (ProvisioningProblemKind.ProviderUnavailable, TwilioProvisioning.ProviderUnavailableCode),
        };
        LogRefused(logger, tenantId, action, code);
        if (result is TwilioCallResult.AuthFailed || auditActor is not null)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (result is TwilioCallResult.AuthFailed)
                await connections.MarkAuthFailedAsync(db, unit.Connection.Id, TwilioProvisioning.AuthFailedCode, ct);
            if (auditActor is not null)
                await AuditAsync(db, unit.Connection.Id, action, unit.Connection.RooftopId, auditActor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }
        return new ProvisioningResult.Problem(kind, code);
    }

    private ProvisioningResult.Problem Refused(Guid tenantId, string action, string code)
    {
        LogRefused(logger, tenantId, action, code);
        return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, code);
    }

    /// <summary>The <c>Ops:ProvisionSms</c> audit row (as <see cref="TwilioProvisioning"/>): the operator, the action, the unit and the outcome code.</summary>
    private static Task AuditAsync(PlatformDbContext db, Guid entityId, string action, Guid? rooftopId, string actor, string outcome, CancellationToken ct) =>
        db.AuditActionAsync(nameof(MessagingOnboarding), entityId, AuditSettings.OpsPrefix + "ProvisionSms",
            JsonSerializer.Serialize(new { Operator = actor, Action = action, RooftopId = rooftopId, Outcome = outcome }, AuditSettings.Json), ct);

    private static ProvisioningView View(string action, Guid? rooftopId, MessagingOnboarding row, Guid connectionId) =>
        new(action, rooftopId, row.Step, row.Status.ToString(), row.ProviderRef, row.LastError, connectionId);

    /// <summary>A webhook URL's host name (null when empty; <c>(not a URL)</c> when unparseable) and whether it is our own webhook host.</summary>
    private static (string? Host, bool Ours) HostOf(string? url, string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (null, false);
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return ("(not a URL)", false);
        return (uri.IdnHost, baseUrl is not null && string.Equals(uri.Host, new Uri(baseUrl).Host, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The host of a webhook URL that is not ours; null for an empty URL or one on our own host. Never the URL itself.</summary>
    private static string? ForeignHost(string? url, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        var ours = new Uri(baseUrl).Host;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return "(not a URL)";
        return string.Equals(uri.Host, ours, StringComparison.OrdinalIgnoreCase) ? null : uri.IdnHost;
    }

    /// <summary>
    /// Final review B4: our host's name when <paramref name="url"/> is on our host but its route key is not one of <paramref name="connectionId"/>'s
    /// (another DealerDynamo connection's webhook: another tenant or brand unit holding keys to the same provider account); null otherwise (empty,
    /// another host, or this connection's active key, or a staged or recently retired key of this connection, resolved through the route table).
    /// Never returns or logs the URL or the key; only the connection id is compared, nothing of another tenant is read or kept. Shared with
    /// <see cref="SendGrid.SendGridAdoption"/>.
    /// </summary>
    internal static async Task<string?> AnotherConnectionsHostAsync(
        PlatformDbContext db, string? url, string baseUrl, string? activeKey, Guid connectionId, string provider, TimeSpan retiredGrace, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || ForeignHost(url, baseUrl) is not null)
            return null;
        var uri = new Uri(url.Trim());
        var key = RouteKeyOf(uri, provider);
        if (key is not null && string.Equals(key, activeKey, StringComparison.Ordinal))
            return null;
        if (key is not null && await ProviderWebhookRouteService.ResolveAsync(db, key, ct, retiredGrace) is { } match && match.ConnectionId == connectionId)
            return null;
        return uri.IdnHost;
    }

    /// <summary>The route key segment of <c>/webhooks/{provider}/{key}/...</c>, else null.</summary>
    internal static string? RouteKeyOf(Uri uri, string provider)
    {
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3 && segments[0] == "webhooks" && segments[1] == provider ? Uri.UnescapeDataString(segments[2]) : null;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static string? Sid(JsonElement item) => TwilioProvisioningClient.Text(item, "sid") is { } sid && IsSid(sid) ? sid : null;

    private static bool IsSid(string? value) =>
        value?.Trim() is { Length: > 0 and <= TwilioConnectionConfig.MaxSidLength } sid && sid.All(char.IsAsciiLetterOrDigit);

    private static async Task<bool> RooftopExistsAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct) =>
        rooftopId != Guid.Empty && await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftopId, ct);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: SMS adoption {Action} done for unit {RooftopId}.")]
    private static partial void LogAdopted(ILogger logger, Guid tenantId, string action, Guid? rooftopId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: SMS adoption {Action} did not complete: {Reason}.")]
    private static partial void LogRefused(ILogger logger, Guid tenantId, string action, string reason);
}
