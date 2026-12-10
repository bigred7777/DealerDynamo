using System.Buffers.Text;
using System.Data;
using System.Text.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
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

/// <summary>Why a provisioning action did not complete (the ops endpoint maps each to an HTTP status and problem type).</summary>
public enum ProvisioningProblemKind
{
    /// <summary>A request field is invalid (400).</summary>
    Invalid,

    /// <summary>The rooftop is not the tenant's (404).</summary>
    NotFound,

    /// <summary>An earlier step is not done (409 <c>onboarding-out-of-order</c>, with the blocking step).</summary>
    OutOfOrder,

    /// <summary>Refused on our side (409, with a reason code).</summary>
    Conflict,

    /// <summary>Another provisioning action of the tenant is running (409 <c>provisioning-busy</c>).</summary>
    Busy,

    /// <summary>A platform setting is missing (503, the reason code names which).</summary>
    NotConfigured,

    /// <summary>The caller may not read the connection's secret (an impersonating operator; 403).</summary>
    Forbidden,

    /// <summary>The profile's If-Match is missing (428).</summary>
    PreconditionRequired,

    /// <summary>The profile's If-Match is stale (412).</summary>
    PreconditionFailed,

    /// <summary>Twilio refused the request (422, reason code <c>twilio-{code}</c> or ours).</summary>
    ProviderRejected,

    /// <summary>Twilio refused the credentials (502 <c>twilio-auth-failed</c>).</summary>
    ProviderAuthFailed,

    /// <summary>A create's outcome is unknown: the step stays InProgress <c>provider-outcome-unknown</c>; the next call looks it up (502).</summary>
    ProviderUnknown,

    /// <summary>Twilio provably did not answer (503 <c>provider-unavailable</c>).</summary>
    ProviderUnavailable,
}

/// <summary>What a provisioning action did: the step it moved (as stored) and the ids it created. Never a credential or profile value.</summary>
public sealed record ProvisioningView(
    string Action, Guid? RooftopId, string? Step, string? Status, string? ProviderRef, string? LastError, Guid? ConnectionId = null,
    Guid? SenderId = null, Guid? InboundAddressId = null, string? Number = null, Guid? MessageId = null)
{
    /// <summary>Plan 4 Task 13: the DNS records the dealer must publish for its own domain (<c>own-domain</c>); null otherwise.</summary>
    public IReadOnlyList<DnsRecordView>? DnsRecords { get; init; }
}

/// <summary>
/// Plan 4 Task 13: one DNS record of a SendGrid domain authentication (<c>cname</c>), as the dealer publishes it. Staff console Task 15:
/// <see cref="Valid"/> is SendGrid's own per-record flag (as of its last validation of the domain).
/// </summary>
public sealed record DnsRecordView(string Host, string Type, string Data, bool Valid);

/// <summary>
/// Staff console Task 15: one webhook a refusal is about, by host name only (never the URL, which can carry another system's token).
/// <see cref="Ours"/>: the host is DealerDynamo's own webhook host (the webhook may belong to another DealerDynamo connection).
/// </summary>
public sealed record WebhookHostView(string Host, bool Ours);

/// <summary>The outcome of a <see cref="TwilioProvisioning"/> action.</summary>
public abstract record ProvisioningResult
{
    private ProvisioningResult() { }

    public sealed record Ok(ProvisioningView View) : ProvisioningResult;

    /// <summary>
    /// Not completed. <see cref="ReasonCode"/> is a short code (never provider text); <see cref="Field"/> names the invalid field;
    /// <see cref="BlockingStep"/> the step to finish first; <see cref="View"/> the step's state when one was moved. Plan 5 Task 8:
    /// <see cref="Detail"/> is a short human explanation for the problem body (never a credential, a full URL or personal data). Staff console
    /// Task 15: <see cref="WebhookHosts"/>, the host names of the webhooks a refusal is about (read in the same request), for the problem body's
    /// <c>webhookHosts</c> extension.
    /// </summary>
    public sealed record Problem(
        ProvisioningProblemKind Kind, string ReasonCode, string? Field = null, string? BlockingStep = null, ProvisioningView? View = null,
        string? Detail = null, IReadOnlyList<WebhookHostView>? WebhookHosts = null)
        : ProvisioningResult;
}

/// <summary>Body of the <c>campaign</c> action.</summary>
public sealed record CampaignInput(string? UseCase, IReadOnlyList<string>? SampleMessages, string? OptInDescription);

/// <summary>Body of the <c>brand</c> action: the brand's company type (Twilio's A2P profile), with the stock listing of a public company.</summary>
public sealed record BrandInput(string? CompanyType, string? StockExchange, string? StockTicker);

/// <summary>
/// Twilio onboarding provisioning (Plan 4 Task 12, spec 7.7; operators only, U-P4-4): the actions behind
/// <c>POST /ops/tenants/{id}/onboarding/sms/...</c>. Stateless (a singleton); every action works on the caller's context with no transaction open
/// (it opens its own, short ones, never across an HTTP call) and the caller's audit actor.
/// <para>
/// <b>Money and real objects: creates are made idempotent here</b> (ruling 1). Twilio's creates are not idempotent, so every action
/// <list type="number">
/// <item>runs under a per-tenant application lock (<c>sp_getapplock</c>, session-owned on the caller's open connection; the reconciler takes
/// the same resource), so two actions of one tenant never interleave; a held lock is <see cref="ProvisioningProblemKind.Busy"/>;</item>
/// <item>records its intent before creating: the step row InProgress (for a number, its deterministic FriendlyName in ProviderRef);</item>
/// <item>looks the object up first by a deterministic name, <see cref="Name"/> (<c>dd-{tenant}-{purpose}[-{unit}]</c>, ids in 22-character
/// base64url so names fit Twilio's 64), or by its parent (a brand by its customer profile, a campaign by its messaging service), and reuses it;</item>
/// <item>never retries a create blind: an unknown outcome (timeout, I/O error, 5xx, a 2xx that is not JSON) leaves the step InProgress with
/// <see cref="OutcomeUnknown"/>, and the next call (look-up first) finds what was created. A number is bought only after listing the subaccount's
/// numbers by that FriendlyName.</item>
/// </list>
/// </para>
/// <para>
/// <b>Credentials.</b> The parent account (<see cref="MessagingProviders.TwilioParentAccountSidKey"/>, config only, ruling 3) is used for
/// subaccounts only; everything else uses the brand unit's subaccount credentials, read through <see cref="ConnectionSecretReader"/> (which
/// refuses while an operator impersonates). A 401 on the subaccount marks the connection AuthFailed and the step ActionRequired
/// <see cref="AuthFailedCode"/> (ruling 6).
/// </para>
/// <para>
/// <b>No personal data out.</b> Step <c>LastError</c>s and logs carry reason codes only: never a Twilio response body, credential, EIN, legal
/// name, address or contact. The business profile is read only through <see cref="OnboardingService.ReadProfileAsync"/> (audited).
/// </para>
/// </summary>
public sealed partial class TwilioProvisioning(
    TwilioProvisioningClient client, ProviderConnectionService connections, ProviderWebhookRouteService routes, ConnectionSecretReader secrets,
    OnboardingService onboarding, MessageService messages, IConfiguration configuration, TimeProvider time, ILogger<TwilioProvisioning> logger)
{
    public const string OutcomeUnknown = "provider-outcome-unknown";
    public const string ProviderUnavailableCode = "provider-unavailable";
    public const string AuthFailedCode = "twilio-auth-failed";
    public const string ParentAuthFailedCode = "twilio-parent-auth-failed";
    public const string ParentNotConfigured = "twilio-parent-not-configured";
    public const string WebhooksNotConfigured = "webhooks-base-url-not-configured";
    public const string Actor = "twilio-provisioning";

    /// <summary>Plan 5 Task 7: the platform-account step is refused while the channel is dealer-owned (409).</summary>
    public const string AccountModeDealerOwned = "account-mode-dealer-owned";

    /// <summary>Twilio's policy for a secondary customer profile (ISV), and for the A2P messaging profile trust product (public constants).</summary>
    public const string SecondaryProfilePolicySid = "RNdfbf3fae0e1107f8aded0e7cead80bf5";

    public const string A2pProfilePolicySid = "RNb0d4771c2c98518d916a3d4cd70a8f8b";

    /// <summary>Twilio's code for "the phone number is already in this messaging service" (adding it again changes nothing).</summary>
    public const string AlreadyInServiceCode = "21710";

    public static readonly IReadOnlySet<string> UseCases = new HashSet<string>(StringComparer.Ordinal)
    {
        "MIXED", "MARKETING", "CUSTOMER_CARE", "ACCOUNT_NOTIFICATION", "LOW_VOLUME", "DELIVERY_NOTIFICATION",
    };

    public static readonly IReadOnlySet<string> CompanyTypes = new HashSet<string>(StringComparer.Ordinal) { "private", "public", "non-profit", "government" };

    public const int MinSamples = 2;
    public const int MaxSamples = 5;
    public const int MinSampleLength = 20;
    public const int MaxSampleLength = 1024;
    public const int MinOptInLength = 40;

    /// <summary>The fixed body of the onboarding test text (Transactional; no personal data).</summary>
    public static string TestSendBody(string rooftopName) =>
        $"This is a test message from {rooftopName} to confirm texting is set up. No reply is needed.";

    private static readonly JsonSerializerOptions AttributesJson = new(JsonSerializerDefaults.General);

    // ---- names and locks ------------------------------------------------------------------------------------------------------------------

    /// <summary>A Guid as 22 base64url characters.</summary>
    public static string ShortId(Guid id) => Base64Url.EncodeToString(id.ToByteArray());

    /// <summary>The deterministic FriendlyName of a provisioned object: <c>dd-{tenant}-{purpose}</c>, or <c>dd-{tenant}-{purpose}-{unit}</c> for a rooftop unit.</summary>
    public static string Name(Guid tenantId, string purpose, Guid? unit = null) =>
        unit is { } u ? $"dd-{ShortId(tenantId)}-{purpose}-{ShortId(u)}" : $"dd-{ShortId(tenantId)}-{purpose}";

    /// <summary>The application-lock resource serialising a tenant's SMS provisioning (operator actions and the reconciler).</summary>
    public static string LockResource(Guid tenantId) => "dd-sms-provisioning:" + tenantId.ToString("N");

    /// <summary>
    /// Takes the tenant's provisioning lock without waiting: session-owned (no transaction is held across HTTP calls), so the caller's connection
    /// stays open until the returned handle is disposed. Null when another holder has it.
    /// </summary>
    internal static async Task<IAsyncDisposable?> LockAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        var resource = new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = LockResource(tenantId) };
        var granted = (await db.Database.SqlQueryRaw<int>(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = @resource, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0; SELECT @r AS Value",
                resource).ToListAsync(ct)).Single() >= 0;
        if (granted)
            return new SessionLock(db, tenantId);
        await db.Database.CloseConnectionAsync();
        return null;
    }

    private sealed class SessionLock(PlatformDbContext db, Guid tenantId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await db.Database.ExecuteSqlRawAsync("EXEC sp_releaseapplock @Resource = @resource, @LockOwner = 'Session'",
                    new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = LockResource(tenantId) });
            }
            finally
            {
                await db.Database.CloseConnectionAsync();
            }
        }
    }

    /// <summary>The parent account's credentials from configuration, or null while either is missing.</summary>
    private TwilioAuth? ParentAuth() =>
        MessagingProviders.MissingProvisioningSetting(configuration, ProviderKind.Twilio) is null
            ? new TwilioAuth(configuration[MessagingProviders.TwilioParentAccountSidKey]!.Trim(), configuration[MessagingProviders.TwilioParentAuthTokenKey]!.Trim())
            : null;

    private static ProvisioningResult.Problem NotConfigured(string code) => new(ProvisioningProblemKind.NotConfigured, code);

    internal static ProvisioningResult.Problem Busy() => new(ProvisioningProblemKind.Busy, "provisioning-busy");

    /// <summary>
    /// Plan 5 Task 7/8: whether the tenant's SMS account is the dealer's own, by the single rule (final review B2:
    /// <see cref="ProviderConnectionService.IsDealerOwnedAsync"/>, a non-disabled dealer-owned SMS connection decides, else
    /// <c>sms.dealerOwnedAccount</c> while there is no SMS connection). Every action that creates something
    /// in a platform subaccount is then refused with <see cref="AccountModeDealerOwned"/>, first, before any provider call; the dealer's existing
    /// objects are connected through <see cref="TwilioAdoption"/> instead.
    /// </summary>
    internal async Task<bool> DealerOwnedAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct) =>
        await ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, ProviderChannel.Sms, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);

    private static ProvisioningResult.Problem DealerOwnedRefused() => new(ProvisioningProblemKind.Conflict, AccountModeDealerOwned);

    // ---- units and connections ------------------------------------------------------------------------------------------------------------

    /// <summary>The brand unit's Twilio connection: the rooftop's (null: the group's) non-disabled Twilio SMS connection, Active first, newest first.</summary>
    public static Task<ProviderConnection?> UnitConnectionAsync(PlatformDbContext db, Guid? rooftopId, CancellationToken ct) =>
        db.Set<ProviderConnection>().AsNoTracking()
            .Where(c => c.Provider == ProviderKind.Twilio && c.Channel == ProviderChannel.Sms && c.RooftopId == rooftopId && c.Status != ProviderConnectionStatus.Disabled)
            .OrderBy(c => c.Status == ProviderConnectionStatus.Active ? 0 : 1).ThenByDescending(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>A member of a connection's config JSON, or null.</summary>
    public static string? ConfigValue(ProviderConnection connection, string name)
    {
        using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(connection.ConfigJson) ? "{}" : connection.ConfigJson);
        return TwilioProvisioningClient.Text(document.RootElement, name);
    }

    /// <summary>The brand unit of a rooftop for SMS: its own once its business profile is Done (a separate EIN), else the group's (null).</summary>
    public static async Task<Guid?> BrandUnitOfAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct)
    {
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId).ToListAsync(ct);
        return OnboardingService.IsOwnBrandUnit(rows) ? rooftopId : null;
    }

    private static Task<MessagingOnboarding?> StepRowAsync(PlatformDbContext db, OnboardingTrack track, Guid? rooftopId, string step, CancellationToken ct) =>
        db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step, ct);

    private static async Task<bool> RooftopExistsAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct) =>
        rooftopId != Guid.Empty && await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftopId, ct);

    /// <summary>The subaccount credentials of a unit's connection (through the reader: refused while an operator impersonates).</summary>
    private async Task<(TwilioAuth? Auth, ProvisioningResult.Problem? Problem)> SubaccountAuthAsync(Guid tenantId, ProviderConnection connection, CancellationToken ct)
    {
        var sid = ConfigValue(connection, "subaccountSid");
        if (string.IsNullOrEmpty(sid) || connection.SecretVersion < 1)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subaccount-missing", BlockingStep: "subaccount"));
        try
        {
            var credentials = await secrets.GetAsync(tenantId, connection.Id, connection.SecretVersion, ct);
            return string.IsNullOrEmpty(credentials.TwilioAuthToken)
                ? (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "subaccount-token-missing"))
                : (new TwilioAuth(sid, credentials.TwilioAuthToken), null);
        }
        catch (SecretAccessDeniedException)
        {
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Forbidden, "secret-access-denied"));
        }
    }

    // ---- step bookkeeping -------------------------------------------------------------------------------------------------------------------

    private async Task<MessagingOnboarding?> SetStepAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status, string? providerRef,
        string? lastError, string actor, CancellationToken ct)
    {
        var result = await onboarding.SetAsync(db, tenantId, track, rooftopId, step, status, providerRef, lastError, actor, ct);
        if (result is not OnboardingWriteResult.Ok ok)
        {
            LogStepRefused(logger, tenantId, track, step, status, result.GetType().Name);
            return null;
        }
        db.ChangeTracker.Clear();
        return await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Id == ok.RowId, ct);
    }

    private static ProvisioningView View(string action, Guid? rooftopId, MessagingOnboarding? row) =>
        new(action, rooftopId, row?.Step, row?.Status.ToString(), row?.ProviderRef, row?.LastError);

    /// <summary>
    /// Records a failed Twilio call on the step (ruling 1/6): unknown → InProgress <see cref="OutcomeUnknown"/>; unavailable → InProgress
    /// <see cref="ProviderUnavailableCode"/>; rejected or gone → ActionRequired with the code; 401 → ActionRequired <see cref="AuthFailedCode"/>
    /// and, when <paramref name="subaccountConnectionId"/> is given, the connection AuthFailed. With <paramref name="keepStatus"/> (a Done step
    /// re-run) the step is left as it is.
    /// </summary>
    private async Task<ProvisioningResult.Problem> FailAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string step, TwilioCallResult result,
        Guid? subaccountConnectionId, string actor, CancellationToken ct, bool keepStatus = false)
    {
        var (kind, status, code) = result switch
        {
            TwilioCallResult.Unknown => (ProvisioningProblemKind.ProviderUnknown, OnboardingStepStatus.InProgress, OutcomeUnknown),
            TwilioCallResult.Unavailable => (ProvisioningProblemKind.ProviderUnavailable, OnboardingStepStatus.InProgress, ProviderUnavailableCode),
            TwilioCallResult.AuthFailed => (ProvisioningProblemKind.ProviderAuthFailed, OnboardingStepStatus.ActionRequired,
                subaccountConnectionId is null ? ParentAuthFailedCode : AuthFailedCode),
            TwilioCallResult.Rejected rejected => (ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired,
                TwilioProvisioningClient.ReasonCode(rejected)),
            TwilioCallResult.NotFound => (ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired, "twilio-not-found"),
            _ => (ProvisioningProblemKind.ProviderUnknown, OnboardingStepStatus.InProgress, OutcomeUnknown),
        };
        LogCallFailed(logger, tenantId, action, step, code);
        MessagingOnboarding? row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (result is TwilioCallResult.AuthFailed && subaccountConnectionId is { } connectionId)
                await connections.MarkAuthFailedAsync(db, connectionId, AuthFailedCode, ct);
            row = keepStatus
                ? await StepRowAsync(db, track, rooftopId, step, ct)
                : await SetStepAsync(db, tenantId, track, rooftopId, step, status, null, code, actor, ct);
            await AuditAsync(db, row?.Id ?? rooftopId ?? tenantId, action, rooftopId, actor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
        }
        return new ProvisioningResult.Problem(kind, code, View: View(action, rooftopId, row));
    }

    /// <summary>The <c>Ops:ProvisionSms</c> audit row: the operator (or system name), the action, the unit and the outcome code. Nothing else.</summary>
    private static Task AuditAsync(PlatformDbContext db, Guid entityId, string action, Guid? rooftopId, string actor, string outcome, CancellationToken ct) =>
        db.AuditActionAsync(nameof(MessagingOnboarding), entityId, AuditSettings.OpsPrefix + "ProvisionSms",
            JsonSerializer.Serialize(new { Operator = actor, Action = action, RooftopId = rooftopId, Outcome = outcome }, AuditSettings.Json), ct);

    /// <summary>Find by look-up, else create: <c>Ok</c> with the object, or the failing call's result. <paramref name="created"/> tells which.</summary>
    private async Task<(TwilioCallResult Result, bool Created)> EnsureAsync(
        TwilioApiHost host, TwilioAuth auth, string listPathAndQuery, string listKey, Func<JsonElement, bool> match, string createPath,
        IEnumerable<KeyValuePair<string, string>> createForm, CancellationToken ct)
    {
        var found = await client.FindAsync(host, auth, listPathAndQuery, listKey, match, ct);
        if (found is not TwilioCallResult.NotFound)
            return (found, false);
        return (await client.PostAsync(host, auth, createPath, createForm, ct), true);
    }

    private static Func<JsonElement, bool> FriendlyName(string name) =>
        item => string.Equals(TwilioProvisioningClient.Text(item, "friendly_name"), name, StringComparison.Ordinal);

    private static string Sid(TwilioCallResult.Ok ok) => TwilioProvisioningClient.Text(ok.Body, "sid") ?? "";

    private static KeyValuePair<string, string> F(string key, string value) => new(key, value);

    private static string Escape(string value) => Uri.EscapeDataString(value);

    // ---- subaccount ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>subaccount</c>: the brand unit's Twilio subaccount and its <see cref="ProviderConnection"/> (Twilio, Sms; Active; the subaccount auth
    /// token stored as its secret through <see cref="ProviderConnectionService.PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, CancellationToken)"/>).
    /// Null rooftop: the group's subaccount, found by its FriendlyName or created. A rooftop (it must have a stored business profile: a separate-EIN
    /// unit): with <c>sms.separateSubaccount</c> effective for it, a subaccount of its own; otherwise a rooftop connection on the group's
    /// subaccount (its token read back from Twilio with the parent credentials), so the unit can carry its own messaging service (spec 7.7: an EIN
    /// rooftop stays in the group's subaccount by default). A unit that already has a connection with a subaccount: returned as it is.
    /// </summary>
    public async Task<ProvisioningResult> SubaccountAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string actor, CancellationToken ct)
    {
        const string action = "subaccount";
        // Plan 5 Task 7: a dealer-owned SMS channel has no platform subaccount (the dealer's own account is connected instead).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        if (ParentAuth() is not { } parent)
            return NotConfigured(ParentNotConfigured);
        if (rooftopId is { } r)
        {
            if (!await RooftopExistsAsync(db, r, ct))
                return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
            var profile = await StepRowAsync(db, OnboardingTrack.SmsBrand, r, OnboardingSteps.BusinessProfile, ct);
            if (profile is null || !await db.Set<MessagingBusinessProfile>().AnyAsync(p => p.OnboardingId == profile.Id, ct))
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "not-a-brand-unit");
        }

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();

        if (await UnitConnectionAsync(db, rooftopId, ct) is { } existing && ConfigValue(existing, "subaccountSid") is { Length: > 0 } && existing.SecretVersion > 0)
            return new ProvisioningResult.Ok(new ProvisioningView(action, rooftopId, null, existing.Status.ToString(), null, existing.LastError, existing.Id));

        var separate = rooftopId is null
            || await EntitlementService.IsEnabledAsync(db, tenantId, rooftopId, EntitlementKeys.SmsSeparateSubaccount, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);
        TwilioCallResult account;
        if (separate)
        {
            var name = Name(tenantId, "sub", rooftopId);
            // Final fix wave (T8): only an active subaccount is reused (a suspended or closed one under our name is never adopted).
            (account, _) = await EnsureAsync(TwilioApiHost.Api, parent, "/2010-04-01/Accounts.json?FriendlyName=" + Escape(name), "accounts",
                item => FriendlyName(name)(item) && TwilioProvisioningClient.Text(item, "status") == "active", "/2010-04-01/Accounts.json", [F("FriendlyName", name)], ct);
        }
        else
        {
            var group = await UnitConnectionAsync(db, null, ct);
            if (group is null || ConfigValue(group, "subaccountSid") is not { Length: > 0 } groupSid)
                return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subaccount-missing", BlockingStep: "subaccount");
            account = await client.GetAsync(TwilioApiHost.Api, parent, $"/2010-04-01/Accounts/{Escape(groupSid)}.json", ct);
        }

        if (account is not TwilioCallResult.Ok ok)
        {
            var code = account switch
            {
                TwilioCallResult.Unknown => OutcomeUnknown,
                TwilioCallResult.AuthFailed => ParentAuthFailedCode,
                TwilioCallResult.Rejected rejected => TwilioProvisioningClient.ReasonCode(rejected),
                TwilioCallResult.NotFound => "twilio-not-found",
                _ => ProviderUnavailableCode,
            };
            LogCallFailed(logger, tenantId, action, "-", code);
            var kind = account switch
            {
                TwilioCallResult.Unknown => ProvisioningProblemKind.ProviderUnknown,
                TwilioCallResult.AuthFailed => ProvisioningProblemKind.ProviderAuthFailed,
                TwilioCallResult.Rejected or TwilioCallResult.NotFound => ProvisioningProblemKind.ProviderRejected,
                _ => ProvisioningProblemKind.ProviderUnavailable,
            };
            return new ProvisioningResult.Problem(kind, code);
        }

        var sid = Sid(ok);
        var token = TwilioProvisioningClient.Text(ok.Body, "auth_token");
        if (sid.Length == 0 || sid.Length > TwilioConnectionConfig.MaxSidLength || !sid.All(char.IsAsciiLetterOrDigit) || string.IsNullOrEmpty(token))
        {
            LogCallFailed(logger, tenantId, action, "-", "twilio-bad-response");
            return new ProvisioningResult.Problem(ProvisioningProblemKind.ProviderUnknown, OutcomeUnknown);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { subaccountSid = sid, region = nameof(TwilioRegion.Us1) }));
        if (await connections.CreateAsync(db, tenantId, rooftopId, ProviderKind.Twilio, ProviderChannel.Sms, config.RootElement, ct)
            is not ConnectionWriteResult.Ok created)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "connection-create-refused");
        if (await connections.PutSecretAsync(db, tenantId, created.ConnectionId, new ProviderCredentials(token, null, null, null), actor, ct)
            is not ConnectionWriteResult.Ok)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "connection-secret-refused");
        var activated = await connections.SetStatusAsync(db, created.ConnectionId, ProviderConnectionStatus.Active, null, ct);
        if (activated is ConnectionWriteResult.Conflict)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "connection-active-exists");
        if (activated is not ConnectionWriteResult.Ok)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "connection-activate-refused");
        await AuditAsync(db, created.ConnectionId, action, rooftopId, actor, separate ? "subaccount" : "group-subaccount", ct);
        await tx.CommitAsync(ct);
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(new ProvisioningView(action, rooftopId, null, nameof(ProviderConnectionStatus.Active), null, null, created.ConnectionId));
    }

    // ---- business profile -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>business-profile</c>: stores the profile when <paramref name="input"/> is given (as <see cref="OnboardingService.PutProfileAsync"/>,
    /// If-Match on the stored profile), then builds and submits the unit's Trust Hub secondary customer profile in its subaccount: the profile, the
    /// business-information and authorized-representative end users, the address and its supporting document (each found by FriendlyName and
    /// updated, or created), their entity assignments (plus the parent's primary profile when configured), the evaluation, and the submission.
    /// The step goes WaitingOnProvider (ProviderRef the profile SID) and the reconciler is scheduled; an approved profile found again is Done.
    /// </summary>
    public async Task<ProvisioningResult> BusinessProfileAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, BusinessProfileInput? input, OnboardingPrecondition? precondition, string businessType,
        string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.BusinessProfile;
        const OnboardingTrack track = OnboardingTrack.SmsBrand;
        // Plan 5 Task 8: nothing is created in a dealer-owned account (its existing objects are adopted: TwilioAdoption).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        if (ParentAuth() is null)
            return NotConfigured(ParentNotConfigured);
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        if (await UnitConnectionAsync(db, rooftopId, ct) is not { } connection)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subaccount-missing", BlockingStep: "subaccount");

        var current = await StepRowAsync(db, track, rooftopId, action, ct);
        if (current is { Status: OnboardingStepStatus.Done or OnboardingStepStatus.WaitingOnProvider } && input is null)
            return await AlreadyAsync(db, tenantId, action, rooftopId, current, ct);
        // An approved profile is never resubmitted by accident: that would take the unit's SMS down until Twilio approves it again. An operator
        // who means it sets the step back first (POST .../sms-brand/business-profile).
        if (current is { Status: OnboardingStepStatus.Done } && input is not null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "business-profile-approved", View: View(action, rooftopId, current));
        // Fix round 1 (M5): nor edited while Twilio reviews it (the submitted profile and the stored one would differ).
        if (current is { Status: OnboardingStepStatus.WaitingOnProvider } && input is not null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "business-profile-in-review", View: View(action, rooftopId, current));

        if (input is not null)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var stored = await onboarding.PutProfileAsync(db, tenantId, rooftopId, input, actor, precondition, ct);
            switch (stored)
            {
                case OnboardingWriteResult.Invalid invalid:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", invalid.Field);
                case OnboardingWriteResult.PreconditionRequired:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.PreconditionRequired, "precondition-required");
                case OnboardingWriteResult.PreconditionFailed:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.PreconditionFailed, "precondition-failed");
                case OnboardingWriteResult.RooftopNotFound:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
                case OnboardingWriteResult.ProfileInReview:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "business-profile-in-review");
                case not OnboardingWriteResult.Ok:
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "profile-refused");
            }
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }

        var profile = await onboarding.ReadProfileAsync(db, tenantId, rooftopId, ct);
        if (profile is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "onboarding-profile-missing");
        var (auth, authProblem) = await SubaccountAuthAsync(tenantId, connection, ct);
        if (auth is null)
            return authProblem!;

        // Intent first: the step is InProgress before anything is created at Twilio.
        if (await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.InProgress, null, null, actor, ct) is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");

        Task<ProvisioningResult.Problem> Fail(TwilioCallResult result) =>
            FailAsync(db, tenantId, action, track, rooftopId, action, result, connection.Id, actor, ct);

        var profileName = Name(tenantId, "profile", rooftopId);
        var (found, _) = await EnsureAsync(TwilioApiHost.TrustHub, auth, "/v1/CustomerProfiles?PageSize=50&FriendlyName=" + Escape(profileName), "results",
            FriendlyName(profileName), "/v1/CustomerProfiles",
            [F("FriendlyName", profileName), F("Email", profile.ContactEmail), F("PolicySid", SecondaryProfilePolicySid)], ct);
        if (found is not TwilioCallResult.Ok customerProfile)
            return await Fail(found);
        var bundle = Sid(customerProfile);
        switch (TwilioProvisioningClient.Text(customerProfile.Body, "status"))
        {
            case "twilio-approved" when input is null:
                return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.Done, bundle, actor, ct);
            case "pending-review" or "in-review" when input is null:
                return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.WaitingOnProvider, bundle, actor, ct);
        }

        var business = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["business_name"] = profile.LegalName,
            ["business_identity"] = "direct_customer",
            ["business_type"] = businessType,
            ["business_industry"] = "AUTOMOTIVE",
            ["business_registration_identifier"] = "EIN",
            ["business_registration_number"] = profile.Ein,
            ["business_regions_of_operation"] = "USA_AND_CANADA",
            ["website_url"] = profile.Website ?? "",
            ["social_media_profile_urls"] = "",
        }, AttributesJson);
        var representative = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["first_name"] = profile.ContactFirstName,
            ["last_name"] = profile.ContactLastName,
            ["email"] = profile.ContactEmail,
            ["phone_number"] = profile.ContactPhone,
            ["business_title"] = "Authorized Representative",
            ["job_position"] = "Other",
        }, AttributesJson);

        var assignments = new List<string>();
        foreach (var (purpose, type, attributes) in new[]
                 {
                     ("biz", "customer_profile_business_information", business),
                     ("rep", "authorized_representative_1", representative),
                 })
        {
            var endUser = await UpsertAsync(auth, "/v1/EndUsers", Name(tenantId, purpose, rooftopId), type, attributes, ct);
            if (endUser is not TwilioCallResult.Ok eu)
                return await Fail(endUser);
            assignments.Add(Sid(eu));
        }

        var addressName = Name(tenantId, "addr", rooftopId);
        var addressForm = new List<KeyValuePair<string, string>>
        {
            F("CustomerName", profile.LegalName), F("Street", profile.Street), F("City", profile.City), F("Region", profile.State),
            F("PostalCode", profile.PostalCode),
        };
        var addressesPath = $"/2010-04-01/Accounts/{Escape(auth.User)}/Addresses";
        var address = await client.FindAsync(TwilioApiHost.Api, auth, addressesPath + ".json?FriendlyName=" + Escape(addressName), "addresses",
            FriendlyName(addressName), ct);
        address = address switch
        {
            TwilioCallResult.Ok existing => await client.PostAsync(TwilioApiHost.Api, auth, $"{addressesPath}/{Escape(Sid(existing))}.json", addressForm, ct),
            TwilioCallResult.NotFound => await client.PostAsync(TwilioApiHost.Api, auth, addressesPath + ".json",
                [.. addressForm, F("FriendlyName", addressName), F("IsoCountry", "US")], ct),
            _ => address,
        };
        if (address is not TwilioCallResult.Ok addressOk)
            return await Fail(address);
        var document = await UpsertAsync(auth, "/v1/SupportingDocuments", Name(tenantId, "addrdoc", rooftopId), "customer_profile_address",
            JsonSerializer.Serialize(new Dictionary<string, object?> { ["address_sids"] = Sid(addressOk) }, AttributesJson), ct);
        if (document is not TwilioCallResult.Ok doc)
            return await Fail(document);
        assignments.Add(Sid(doc));
        if (configuration[MessagingProviders.TwilioPrimaryCustomerProfileSidKey] is { Length: > 0 } primary)
            assignments.Add(primary.Trim());

        if (await AssignAsync(auth, $"/v1/CustomerProfiles/{Escape(bundle)}/EntityAssignments", assignments, ct) is { } assignFailed)
            return await Fail(assignFailed);
        var evaluation = await client.PostAsync(TwilioApiHost.TrustHub, auth, $"/v1/CustomerProfiles/{Escape(bundle)}/Evaluations",
            [F("PolicySid", SecondaryProfilePolicySid)], ct);
        if (evaluation is not TwilioCallResult.Ok evaluated)
            return await Fail(evaluation);
        if (TwilioProvisioningClient.Text(evaluated.Body, "status") != "compliant")
            return await NonCompliantAsync(db, tenantId, action, track, rooftopId, bundle, actor, ct);
        var submitted = await client.PostAsync(TwilioApiHost.TrustHub, auth, $"/v1/CustomerProfiles/{Escape(bundle)}", [F("Status", "pending-review")], ct);
        if (submitted is not TwilioCallResult.Ok)
            return await Fail(submitted);
        return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.WaitingOnProvider, bundle, actor, ct);
    }

    private async Task<ProvisioningResult> NonCompliantAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string providerRef, string actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.ActionRequired, providerRef, "trust-hub-noncompliant", actor, ct);
        await AuditAsync(db, row?.Id ?? tenantId, action, rooftopId, actor, "failed:trust-hub-noncompliant", ct);
        await tx.CommitAsync(ct);
        return new ProvisioningResult.Problem(ProvisioningProblemKind.ProviderRejected, "trust-hub-noncompliant", View: View(action, rooftopId, row));
    }

    /// <summary>Finds a Trust Hub end user or supporting document by FriendlyName and updates its attributes, or creates it.</summary>
    private async Task<TwilioCallResult> UpsertAsync(TwilioAuth auth, string collection, string name, string type, string attributes, CancellationToken ct)
    {
        var found = await client.FindAsync(TwilioApiHost.TrustHub, auth, collection + "?PageSize=1000", "results", FriendlyName(name), ct);
        return found switch
        {
            TwilioCallResult.Ok existing => await client.PostAsync(TwilioApiHost.TrustHub, auth, $"{collection}/{Escape(Sid(existing))}",
                [F("Attributes", attributes)], ct),
            TwilioCallResult.NotFound => await client.PostAsync(TwilioApiHost.TrustHub, auth, collection,
                [F("FriendlyName", name), F("Type", type), F("Attributes", attributes)], ct),
            _ => found,
        };
    }

    /// <summary>Assigns each object not yet assigned to the bundle. Null when all are assigned, else the failing call's result.</summary>
    private async Task<TwilioCallResult?> AssignAsync(TwilioAuth auth, string assignmentsPath, IReadOnlyList<string> objectSids, CancellationToken ct)
    {
        foreach (var objectSid in objectSids)
        {
            var found = await client.FindAsync(TwilioApiHost.TrustHub, auth, assignmentsPath + "?PageSize=1000", "results",
                item => TwilioProvisioningClient.Text(item, "object_sid") == objectSid, ct);
            if (found is TwilioCallResult.Ok)
                continue;
            if (found is not TwilioCallResult.NotFound)
                return found;
            var assigned = await client.PostAsync(TwilioApiHost.TrustHub, auth, assignmentsPath, [F("ObjectSid", objectSid)], ct);
            if (assigned is not TwilioCallResult.Ok)
                return assigned;
        }

        return null;
    }

    /// <summary>Records the step's new state (and schedules the reconciler when it waits on Twilio), with the audit row, in one transaction.</summary>
    private async Task<ProvisioningResult> FinishAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, OnboardingStepStatus status, string providerRef,
        string actor, CancellationToken ct, Func<Task>? alsoInTransaction = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await SetStepAsync(db, tenantId, track, rooftopId, action, status, providerRef, null, actor, ct);
        if (row is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");
        if (alsoInTransaction is not null)
            await alsoInTransaction();
        if (status == OnboardingStepStatus.WaitingOnProvider)
            await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
        await AuditAsync(db, row.Id, action, rooftopId, actor, status.ToString(), ct);
        await tx.CommitAsync(ct);
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, row));
    }

    /// <summary>
    /// A brand-unit action found its step already Done or WaitingOnProvider: answered as it is. Final fix wave (F7): a waiting step (re)schedules
    /// the tenant's reconciler, so an operator's call revives a reconciler job that gave up.
    /// </summary>
    private async Task<ProvisioningResult> AlreadyAsync(PlatformDbContext db, Guid tenantId, string action, Guid? rooftopId, MessagingOnboarding current, CancellationToken ct)
    {
        if (current.Status == OnboardingStepStatus.WaitingOnProvider)
            await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
        return new ProvisioningResult.Ok(View(action, rooftopId, current));
    }

    /// <summary>Common checks of a brand-unit action: the rooftop (404), the unit's connection, the previous step Done (409), the lock.</summary>
    private async Task<(ProviderConnection? Connection, ProvisioningResult.Problem? Problem)> BrandUnitAsync(
        PlatformDbContext db, Guid? rooftopId, string previousStep, CancellationToken ct)
    {
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found"));
        if (await UnitConnectionAsync(db, rooftopId, ct) is not { } connection)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subaccount-missing", BlockingStep: "subaccount"));
        if (await StepRowAsync(db, OnboardingTrack.SmsBrand, rooftopId, previousStep, ct) is not { Status: OnboardingStepStatus.Done })
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: previousStep));
        return (connection, null);
    }

    // ---- brand ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>brand</c> (business profile Done): the unit's A2P messaging profile trust product (found by FriendlyName or created; its end user, the
    /// customer profile assigned, evaluated, submitted), then the brand registration (found by its customer profile, else created; a FAILED one is
    /// resubmitted). The step goes WaitingOnProvider (ProviderRef the brand SID); an approved brand found again is Done.
    /// </summary>
    public async Task<ProvisioningResult> BrandAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, BrandInput input, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Brand;
        const OnboardingTrack track = OnboardingTrack.SmsBrand;
        // Plan 5 Task 8: nothing is created in a dealer-owned account (its existing objects are adopted: TwilioAdoption).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        var companyType = string.IsNullOrWhiteSpace(input.CompanyType) ? "private" : input.CompanyType.Trim().ToLowerInvariant();
        if (!CompanyTypes.Contains(companyType))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "companyType");
        if (companyType == "public" && (string.IsNullOrWhiteSpace(input.StockExchange) || string.IsNullOrWhiteSpace(input.StockTicker)))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", string.IsNullOrWhiteSpace(input.StockExchange) ? "stockExchange" : "stockTicker");
        if (ParentAuth() is null)
            return NotConfigured(ParentNotConfigured);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        var (connection, problem) = await BrandUnitAsync(db, rooftopId, OnboardingSteps.BusinessProfile, ct);
        if (connection is null)
            return problem!;
        var current = await StepRowAsync(db, track, rooftopId, action, ct);
        if (current is { Status: OnboardingStepStatus.Done or OnboardingStepStatus.WaitingOnProvider })
            return await AlreadyAsync(db, tenantId, action, rooftopId, current, ct);
        var bundle = (await StepRowAsync(db, track, rooftopId, OnboardingSteps.BusinessProfile, ct))?.ProviderRef;
        if (string.IsNullOrEmpty(bundle))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "business-profile-not-submitted");
        var profile = await onboarding.ReadProfileAsync(db, tenantId, rooftopId, ct);
        if (profile is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "onboarding-profile-missing");
        var (auth, authProblem) = await SubaccountAuthAsync(tenantId, connection, ct);
        if (auth is null)
            return authProblem!;
        if (await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.InProgress, null, null, actor, ct) is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");

        Task<ProvisioningResult.Problem> Fail(TwilioCallResult result) =>
            FailAsync(db, tenantId, action, track, rooftopId, action, result, connection.Id, actor, ct);

        // The brand first: one already registered for this customer profile is never registered again.
        var brand = await client.FindAsync(TwilioApiHost.Messaging, auth, "/v1/a2p/BrandRegistrations?PageSize=1000", "data",
            item => TwilioProvisioningClient.Text(item, "customer_profile_bundle_sid") == bundle, ct);
        if (brand is TwilioCallResult.Ok existingBrand)
        {
            var brandSid = Sid(existingBrand);
            switch (TwilioProvisioningClient.Text(existingBrand.Body, "status"))
            {
                case "APPROVED":
                    return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.Done, brandSid, actor, ct);
                case "FAILED":
                    var resubmitted = await client.PostAsync(TwilioApiHost.Messaging, auth, $"/v1/a2p/BrandRegistrations/{Escape(brandSid)}", [], ct);
                    if (resubmitted is not TwilioCallResult.Ok)
                        return await Fail(resubmitted);
                    break;
            }
            return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.WaitingOnProvider, brandSid, actor, ct);
        }
        if (brand is not TwilioCallResult.NotFound)
            return await Fail(brand);

        var productName = Name(tenantId, "a2p", rooftopId);
        var (product, _) = await EnsureAsync(TwilioApiHost.TrustHub, auth, "/v1/TrustProducts?PageSize=50&FriendlyName=" + Escape(productName), "results",
            FriendlyName(productName), "/v1/TrustProducts",
            [F("FriendlyName", productName), F("Email", profile.ContactEmail), F("PolicySid", A2pProfilePolicySid)], ct);
        if (product is not TwilioCallResult.Ok productOk)
            return await Fail(product);
        var productSid = Sid(productOk);
        var a2pAttributes = new Dictionary<string, object?> { ["company_type"] = companyType };
        if (companyType == "public")
        {
            a2pAttributes["stock_exchange"] = input.StockExchange!.Trim();
            a2pAttributes["stock_ticker"] = input.StockTicker!.Trim();
        }
        var endUser = await UpsertAsync(auth, "/v1/EndUsers", Name(tenantId, "a2pinfo", rooftopId), "us_a2p_messaging_profile_information",
            JsonSerializer.Serialize(a2pAttributes, AttributesJson), ct);
        if (endUser is not TwilioCallResult.Ok endUserOk)
            return await Fail(endUser);
        if (await AssignAsync(auth, $"/v1/TrustProducts/{Escape(productSid)}/EntityAssignments", [Sid(endUserOk), bundle], ct) is { } assignFailed)
            return await Fail(assignFailed);
        if (TwilioProvisioningClient.Text(productOk.Body, "status") is null or "draft" or "twilio-rejected")
        {
            var evaluation = await client.PostAsync(TwilioApiHost.TrustHub, auth, $"/v1/TrustProducts/{Escape(productSid)}/Evaluations",
                [F("PolicySid", A2pProfilePolicySid)], ct);
            if (evaluation is not TwilioCallResult.Ok evaluated)
                return await Fail(evaluation);
            if (TwilioProvisioningClient.Text(evaluated.Body, "status") != "compliant")
                return await NonCompliantAsync(db, tenantId, action, track, rooftopId, productSid, actor, ct);
            var submitted = await client.PostAsync(TwilioApiHost.TrustHub, auth, $"/v1/TrustProducts/{Escape(productSid)}", [F("Status", "pending-review")], ct);
            if (submitted is not TwilioCallResult.Ok)
                return await Fail(submitted);
        }

        var created = await client.PostAsync(TwilioApiHost.Messaging, auth, "/v1/a2p/BrandRegistrations",
            [F("CustomerProfileBundleSid", bundle), F("A2PProfileBundleSid", productSid), F("BrandType", "STANDARD")], ct);
        if (created is not TwilioCallResult.Ok createdBrand)
            return await Fail(created);
        return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.WaitingOnProvider, Sid(createdBrand), actor, ct);
    }

    // ---- campaign ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The campaign's opt-in description pre-fill (<see cref="CampaignRegistrationText"/>): the unit's brand name (its stored legal name, else the
    /// rooftop's or tenant's name) and, only when <c>sms.allowThirdPartyLeadConsent</c> is effective for the unit, the allowlisted lead sources.
    /// </summary>
    public async Task<string> CampaignTextAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        var brand = await BrandNameAsync(db, rooftopId, ct);
        var now = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);
        IReadOnlyList<string>? sources = null;
        if (await EntitlementService.IsEnabledAsync(db, tenantId, rooftopId, EntitlementKeys.SmsAllowThirdPartyLeadConsent, now, ct))
            sources = await (from a in db.Set<ThirdPartyConsentSource>().AsNoTracking()
                             join s in db.Set<LeadSource>().AsNoTracking() on a.LeadSourceId equals s.Id
                             select s.Name).ToListAsync(ct);
        return CampaignRegistrationText.Build(brand, sources);
    }

    private static async Task<string> BrandNameAsync(PlatformDbContext db, Guid? rooftopId, CancellationToken ct)
    {
        var legal = await (from o in db.Set<MessagingOnboarding>().AsNoTracking()
                           join p in db.Set<MessagingBusinessProfile>().AsNoTracking() on o.Id equals p.OnboardingId
                           where o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId && o.Step == OnboardingSteps.BusinessProfile
                           select p.LegalName).SingleOrDefaultAsync(ct);
        if (!string.IsNullOrWhiteSpace(legal))
            return legal;
        return rooftopId is { } r
            ? await db.Set<Rooftop>().AsNoTracking().Where(x => x.Id == r).Select(x => x.Name).SingleAsync(ct)
            : await db.Set<Tenant>().AsNoTracking().Select(t => t.Name).FirstAsync(ct);
    }

    /// <summary>
    /// <c>campaign</c> (brand Done): one campaign per brand unit (U-P4-6). Ensures the unit's messaging service (found by FriendlyName or
    /// created; recorded on the <c>messaging-service</c> step, InProgress, and in the connection's config), then its campaign (found under the
    /// service and reused; a FAILED one is deleted and registered again) with the use case, the samples (2 to 5, each naming the brand) and the
    /// opt-in description (the operator's, else <see cref="CampaignTextAsync"/>). The step goes WaitingOnProvider (ProviderRef the campaign SID).
    /// A rooftop that is not its own brand unit is refused: per-rooftop campaigns (<c>sms.campaignPerRooftop</c>) are not built in v1.
    /// </summary>
    public async Task<ProvisioningResult> CampaignAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, CampaignInput input, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Campaign;
        const OnboardingTrack track = OnboardingTrack.SmsBrand;
        // Plan 5 Task 8: nothing is created in a dealer-owned account (its existing objects are adopted: TwilioAdoption).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        var useCase = input.UseCase?.Trim().ToUpperInvariant();
        if (useCase is null || !UseCases.Contains(useCase))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "useCase");
        var samples = input.SampleMessages?.Select(s => s?.Trim() ?? "").ToList() ?? [];
        if (samples.Count is < MinSamples or > MaxSamples || samples.Any(s => s.Length is < MinSampleLength or > MaxSampleLength || s.Any(char.IsControl)))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "sampleMessages");
        var optIn = string.IsNullOrWhiteSpace(input.OptInDescription) ? null : input.OptInDescription.Trim();
        if (optIn is { Length: < MinOptInLength or > CampaignRegistrationText.MaxLength })
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "optInDescription");
        // Fix round 1 (M2): an operator's own description tells the truth about third-party consent: it describes the allowlisted lead-source
        // flow exactly when the override is effective for the unit (spec 7.9 safeguard 3).
        if (optIn is not null)
        {
            var thirdParty = await EntitlementService.IsEnabledAsync(db, tenantId, rooftopId, EntitlementKeys.SmsAllowThirdPartyLeadConsent,
                EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);
            var describes = optIn.Contains(CampaignRegistrationText.ThirdPartyMarker, StringComparison.Ordinal);
            if (thirdParty && !describes)
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "opt-in-must-describe-third-party", "optInDescription");
            if (!thirdParty && describes)
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "opt-in-must-not-describe-third-party", "optInDescription");
        }
        if (ParentAuth() is null)
            return NotConfigured(ParentNotConfigured);
        if (rooftopId is { } r && await RooftopExistsAsync(db, r, ct) && await BrandUnitOfAsync(db, r, ct) is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict,
                await EntitlementService.IsEnabledAsync(db, tenantId, r, EntitlementKeys.SmsCampaignPerRooftop, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct)
                    ? "campaign-per-rooftop-not-supported" : "not-a-brand-unit");

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        var (connection, problem) = await BrandUnitAsync(db, rooftopId, OnboardingSteps.Brand, ct);
        if (connection is null)
            return problem!;
        var current = await StepRowAsync(db, track, rooftopId, action, ct);
        if (current is { Status: OnboardingStepStatus.Done or OnboardingStepStatus.WaitingOnProvider })
            return await AlreadyAsync(db, tenantId, action, rooftopId, current, ct);
        var brandSid = (await StepRowAsync(db, track, rooftopId, OnboardingSteps.Brand, ct))?.ProviderRef;
        if (string.IsNullOrEmpty(brandSid))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "brand-not-registered");
        var brandName = await BrandNameAsync(db, rooftopId, ct);
        if (samples.Any(s => !s.Contains(brandName, StringComparison.OrdinalIgnoreCase)))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "sample-must-name-brand", "sampleMessages");
        optIn ??= await CampaignTextAsync(db, tenantId, rooftopId, ct);
        var (auth, authProblem) = await SubaccountAuthAsync(tenantId, connection, ct);
        if (auth is null)
            return authProblem!;

        // The messaging service holds the campaign (Twilio registers a campaign under a service), so it is ensured here; the messaging-service
        // step later sets its webhooks and confirms the campaign is attached.
        if (await SetStepAsync(db, tenantId, track, rooftopId, OnboardingSteps.MessagingService, OnboardingStepStatus.InProgress, null, null, actor, ct) is null
            || await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.InProgress, null, null, actor, ct) is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");
        var serviceName = Name(tenantId, "svc", rooftopId);
        var (service, _) = await EnsureAsync(TwilioApiHost.Messaging, auth, "/v1/Services?PageSize=1000", "services", FriendlyName(serviceName),
            "/v1/Services", [F("FriendlyName", serviceName), F("UseInboundWebhookOnNumber", "false")], ct);
        if (service is not TwilioCallResult.Ok serviceOk)
        {
            await FailAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.MessagingService, service, connection.Id, actor, ct);
            return await FailAsync(db, tenantId, action, track, rooftopId, action, service, connection.Id, actor, ct);
        }
        var serviceSid = Sid(serviceOk);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await SetStepAsync(db, tenantId, track, rooftopId, OnboardingSteps.MessagingService, OnboardingStepStatus.InProgress, serviceSid, null, actor, ct);
            await connections.SetConfigValuesAsync(db, connection.Id, new Dictionary<string, string> { ["messagingServiceSid"] = serviceSid }, ct);
            await tx.CommitAsync(ct);
        }

        Task<ProvisioningResult.Problem> Fail(TwilioCallResult result) =>
            FailAsync(db, tenantId, action, track, rooftopId, action, result, connection.Id, actor, ct);

        var compliancePath = $"/v1/Services/{Escape(serviceSid)}/Compliance/Usa2p";
        var existing = await client.FindAsync(TwilioApiHost.Messaging, auth, compliancePath + "?PageSize=1000", "compliance", _ => true, ct);
        if (existing is TwilioCallResult.Ok found)
        {
            var status = TwilioProvisioningClient.Text(found.Body, "campaign_status");
            // Plan 4 Task 14 fix round 1 (M2): a found campaign that reports its MPS stores its throughput, as the reconciler does (source twilio,
            // never over an operator's value), in the same transaction as the step.
            var perMinute = Campaigns.BrandThroughput.PerMinuteFromCampaign(found.Body);
            Func<Task>? storeThroughput = perMinute is { } rate
                ? () => onboarding.SetCampaignThroughputAsync(db, tenantId, rooftopId, rate, Campaigns.BrandThroughput.SourceTwilio, actor, null, ct)
                : null;
            if (status != "FAILED")
                return await FinishAsync(db, tenantId, action, track, rooftopId,
                    status == "VERIFIED" ? OnboardingStepStatus.Done : OnboardingStepStatus.WaitingOnProvider, Sid(found), actor, ct, storeThroughput);
            var deleted = await client.DeleteAsync(TwilioApiHost.Messaging, auth, $"{compliancePath}/{Escape(Sid(found))}", ct);
            if (deleted is not (TwilioCallResult.Ok or TwilioCallResult.NotFound))
                return await Fail(deleted);
        }
        else if (existing is not TwilioCallResult.NotFound)
            return await Fail(existing);

        var links = samples.Any(s => s.Contains("http://", StringComparison.OrdinalIgnoreCase) || s.Contains("https://", StringComparison.OrdinalIgnoreCase)
                                     || s.Contains("www.", StringComparison.OrdinalIgnoreCase));
        var form = new List<KeyValuePair<string, string>>
        {
            F("BrandRegistrationSid", brandSid), F("UsAppToPersonUsecase", useCase), F("MessageFlow", optIn),
            F("Description", $"{brandName} texts its own customers about vehicle sales and service: replies to their inquiries, appointment reminders and offers."),
            F("HasEmbeddedLinks", links ? "true" : "false"), F("HasEmbeddedPhone", "false"),
            F("HelpMessage", $"{brandName}: reply STOP to opt out. Msg & data rates may apply."),
            F("OptOutMessage", $"{brandName}: you are unsubscribed and will receive no more messages."),
        };
        form.AddRange(samples.Select(s => F("MessageSamples", s)));
        var created = await client.PostAsync(TwilioApiHost.Messaging, auth, compliancePath, form, ct);
        if (created is not TwilioCallResult.Ok campaign)
            return await Fail(created);
        return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.WaitingOnProvider, Sid(campaign), actor, ct);
    }

    // ---- messaging service ------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>messaging-service</c> (campaign Done): rotates the unit connection's webhook route key (activation's key is shown nowhere) and sets the
    /// service's inbound and status URLs to the route-keyed webhooks (<c>{Webhooks:PublicBaseUrl}/webhooks/twilio/{key}/sms|status</c>), then
    /// confirms the campaign is attached to it. Done (ProviderRef the service SID). May be run again (a new key, the same URLs shape); a failure of
    /// a re-run leaves a Done step Done.
    /// </summary>
    public async Task<ProvisioningResult> MessagingServiceAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.MessagingService;
        const OnboardingTrack track = OnboardingTrack.SmsBrand;
        // Plan 5 Task 8: nothing is created in a dealer-owned account (its existing objects are adopted: TwilioAdoption).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        if (ParentAuth() is null)
            return NotConfigured(ParentNotConfigured);
        if (MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]) is not { } baseUrl)
            return NotConfigured(WebhooksNotConfigured);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        var (connection, problem) = await BrandUnitAsync(db, rooftopId, OnboardingSteps.Campaign, ct);
        if (connection is null)
            return problem!;
        var current = await StepRowAsync(db, track, rooftopId, action, ct);
        var wasDone = current is { Status: OnboardingStepStatus.Done };
        var serviceSid = ConfigValue(connection, "messagingServiceSid") ?? current?.ProviderRef;
        var campaignSid = (await StepRowAsync(db, track, rooftopId, OnboardingSteps.Campaign, ct))?.ProviderRef;
        if (string.IsNullOrEmpty(serviceSid) || string.IsNullOrEmpty(campaignSid))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "campaign-not-registered");
        var (auth, authProblem) = await SubaccountAuthAsync(tenantId, connection, ct);
        if (auth is null)
            return authProblem!;

        Task<ProvisioningResult.Problem> Fail(TwilioCallResult result) =>
            FailAsync(db, tenantId, action, track, rooftopId, action, result, connection.Id, actor, ct, keepStatus: wasDone);

        var servicePath = $"/v1/Services/{Escape(serviceSid)}";
        // Final fix wave (F6): a key staged by an earlier run that Twilio already has but that was never promoted is promoted first (when Twilio
        // still carries it), before a new key is staged.
        if (WebhookPromotion.Read(current?.ConfigJson) is not null)
        {
            var outcome = await WebhookPromotion.FinishAsync(db, onboarding, routes, tenantId, track, rooftopId, action, connection.Id, ProviderKind.Twilio,
                async c => await client.GetAsync(TwilioApiHost.Messaging, auth, servicePath, c) is TwilioCallResult.Ok ok
                    ? (true, TwilioProvisioningClient.Text(ok.Body, "inbound_request_url")) : (false, null),
                ProviderWebhookRouteService.RetiredGrace(configuration), time.GetUtcNow().UtcDateTime, actor, ct);
            LogPendingPromotion(logger, tenantId, connection.Id, outcome.ToString());
            db.ChangeTracker.Clear();
        }

        // Two-phase key rotation (fix round 1, I2): the new key is staged (it already routes) while the live key stays active; it is promoted
        // (the old one retired) only once Twilio has the new URLs. A failed update leaves Twilio and our active key as they were.
        (Guid Id, string Key) staged;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            staged = await routes.StageAsync(db, tenantId, connection.Id, ProviderKind.Twilio, ct);
            await tx.CommitAsync(ct);
        }
        // F2: with Twilio's connection overrides (retry a 5xx and timeouts); compared without them when read back.
        var inboundUrl = baseUrl + TwilioSmsProvider.InboundPath(staged.Key) + TwilioSmsProvider.ConnectionOverrides;
        var statusUrl = baseUrl + TwilioSmsProvider.StatusPath(staged.Key) + TwilioSmsProvider.ConnectionOverrides;
        var updated = await client.PostAsync(TwilioApiHost.Messaging, auth, servicePath,
            [F("InboundRequestUrl", inboundUrl), F("InboundMethod", "POST"), F("StatusCallback", statusUrl), F("UseInboundWebhookOnNumber", "false")], ct);
        if (updated is TwilioCallResult.Unknown)
        {
            // Maybe applied: a read of the service decides. Confirmed new URLs count as success; anything else as not applied.
            var read = await client.GetAsync(TwilioApiHost.Messaging, auth, servicePath, ct);
            if (read is TwilioCallResult.Ok service
                && TwilioSmsProvider.WithoutFragment(TwilioProvisioningClient.Text(service.Body, "inbound_request_url")) == TwilioSmsProvider.WithoutFragment(inboundUrl)
                && TwilioSmsProvider.WithoutFragment(TwilioProvisioningClient.Text(service.Body, "status_callback")) == TwilioSmsProvider.WithoutFragment(statusUrl))
                updated = service;
        }
        if (updated is not TwilioCallResult.Ok)
        {
            if (!wasDone)
                return await Fail(updated);
            return await WebhookUpdateFailedAsync(db, tenantId, rooftopId, serviceSid, connection.Id, updated, actor, ct);
        }
        try
        {
            // The test seam runs inside the try, so a test can fail the promotion (F6).
            if (BeforePromote is { } hook)
                await hook(staged.Id);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await routes.PromoteAsync(db, tenantId, connection.Id, ProviderKind.Twilio, staged.Id, ct, ProviderWebhookRouteService.RetiredGrace(configuration));
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (e.Number == 50044)
        {
            // Fix round 3: the staged key is no longer promotable (it aged past the grace between staging and promotion). Recorded on the step,
            // never a 500: a Done step stays Done with webhook-update-failed and the old key active; otherwise ActionRequired.
            db.ChangeTracker.Clear();
            LogPromoteFailed(logger, tenantId, connection.Id, staged.Id);
            if (wasDone)
                return await WebhookUpdateFailedAsync(db, tenantId, rooftopId, serviceSid, connection.Id, updated, actor, ct, ProvisioningProblemKind.Conflict);
            return await PromoteFailedAsync(db, tenantId, rooftopId, serviceSid, actor, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Final fix wave (F6): any other promotion failure. Twilio has the staged key's URLs (it routes for the grace), so it is recorded for
            // the reconciler (or the next re-run) to promote: LastError webhook-promote-pending, the staged key in the step's ConfigJson.
            db.ChangeTracker.Clear();
            LogPromotePending(logger, tenantId, connection.Id, staged.Id, e.GetType().Name);
            var row = await PromotePendingAsync(db, tenantId, track, rooftopId, action, wasDone ? OnboardingStepStatus.Done : OnboardingStepStatus.ActionRequired,
                serviceSid, staged, OnboardingSteps.MessagingService, actor, ct);
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhookPromotion.PendingCode, View: View(action, rooftopId, row));
        }

        var attached = await client.GetAsync(TwilioApiHost.Messaging, auth, $"{servicePath}/Compliance/Usa2p/{Escape(campaignSid)}", ct);
        if (attached is TwilioCallResult.NotFound && !wasDone)
            return await CampaignNotAttachedAsync(db, tenantId, rooftopId, serviceSid, actor, ct);
        if (attached is not TwilioCallResult.Ok)
            return await Fail(attached);
        return await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingStepStatus.Done, serviceSid, actor, ct);
    }

    /// <summary>
    /// A re-run of a Done <c>messaging-service</c> whose URL update failed (fix round 1, I2): Twilio still has the URLs of the active key, which stays
    /// active; the staged key is left to age out. The step stays Done with <c>LastError</c> <c>webhook-update-failed</c>.
    /// </summary>
    private async Task<ProvisioningResult> WebhookUpdateFailedAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, string serviceSid, Guid connectionId, TwilioCallResult result, string actor, CancellationToken ct,
        ProvisioningProblemKind? kindOverride = null)
    {
        const string code = "webhook-update-failed";
        LogCallFailed(logger, tenantId, OnboardingSteps.MessagingService, OnboardingSteps.MessagingService, code);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (result is TwilioCallResult.AuthFailed)
            await connections.MarkAuthFailedAsync(db, connectionId, AuthFailedCode, ct);
        var row = await SetStepAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, OnboardingSteps.MessagingService, OnboardingStepStatus.Done,
            serviceSid, code, actor, ct);
        await AuditAsync(db, row?.Id ?? tenantId, OnboardingSteps.MessagingService, rooftopId, actor, "failed:" + code, ct);
        await tx.CommitAsync(ct);
        var kind = kindOverride ?? result switch
        {
            TwilioCallResult.Unavailable => ProvisioningProblemKind.ProviderUnavailable,
            TwilioCallResult.AuthFailed => ProvisioningProblemKind.ProviderAuthFailed,
            TwilioCallResult.Unknown => ProvisioningProblemKind.ProviderUnknown,
            _ => ProvisioningProblemKind.ProviderRejected,
        };
        return new ProvisioningResult.Problem(kind, code, View: View(OnboardingSteps.MessagingService, rooftopId, row));
    }

    /// <summary>F6: records a staged key Twilio has but that could not be promoted (see <see cref="WebhookPromotion.RecordPendingAsync"/>).</summary>
    private Task<MessagingOnboarding?> PromotePendingAsync(
        PlatformDbContext db, Guid tenantId, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status, string? providerRef,
        (Guid Id, string Key) staged, string action, string actor, CancellationToken ct) =>
        WebhookPromotion.RecordPendingAsync(db, onboarding, tenantId, track, rooftopId, step, status, providerRef, staged, time.GetUtcNow().UtcDateTime, actor,
            rowId => AuditAsync(db, rowId, action, rooftopId, actor, "failed:" + WebhookPromotion.PendingCode, ct), ct);

    /// <summary>Test seam (fix round 3): awaited between the URL update and the promotion, with the staged key's row id.</summary>
    internal Func<Guid, Task>? BeforePromote { get; set; }

    /// <summary>A first <c>messaging-service</c> run whose staged key could not be promoted: ActionRequired <c>webhook-promote-failed</c> (409).</summary>
    private async Task<ProvisioningResult> PromoteFailedAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string serviceSid, string actor, CancellationToken ct)
    {
        const string code = "webhook-promote-failed";
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await SetStepAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, OnboardingSteps.MessagingService, OnboardingStepStatus.ActionRequired,
            serviceSid, code, actor, ct);
        await AuditAsync(db, row?.Id ?? tenantId, OnboardingSteps.MessagingService, rooftopId, actor, "failed:" + code, ct);
        await tx.CommitAsync(ct);
        return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, code, View: View(OnboardingSteps.MessagingService, rooftopId, row));
    }

    private async Task<ProvisioningResult> CampaignNotAttachedAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string serviceSid, string actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await SetStepAsync(db, tenantId, OnboardingTrack.SmsBrand, rooftopId, OnboardingSteps.MessagingService, OnboardingStepStatus.ActionRequired,
            serviceSid, "campaign-not-attached", actor, ct);
        await AuditAsync(db, row?.Id ?? tenantId, OnboardingSteps.MessagingService, rooftopId, actor, "failed:campaign-not-attached", ct);
        await tx.CommitAsync(ct);
        return new ProvisioningResult.Problem(ProvisioningProblemKind.ProviderRejected, "campaign-not-attached",
            View: View(OnboardingSteps.MessagingService, rooftopId, row));
    }

    // ---- number -----------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>number</c>: buys a 10DLC number for the rooftop (its brand unit's messaging service must be Done) and makes it the rooftop's sender:
    /// <list type="number">
    /// <item>refused (409 <c>numbers-per-rooftop-exceeded</c>) when the rooftop already has <c>sms.numbersPerRooftop</c> senders;</item>
    /// <item>the k-th number's FriendlyName is deterministic (<c>dd-{tenant}-num{k}-{rooftop}</c>, k = senders + 1) and recorded as intent
    /// (the rooftop's <c>number</c> step InProgress with that name, while the step is not yet Done);</item>
    /// <item>the subaccount's numbers are listed by that FriendlyName first: one bought earlier (an unknown outcome) is reused, never bought again;
    /// otherwise the first available local number (in <paramref name="areaCode"/> when given) is bought;</item>
    /// <item>the number is put in the messaging service's sender pool (Twilio 21711 otherwise); it must succeed before any sender is created;</item>
    /// <item>in one transaction: the <see cref="ProviderSender"/> (Active; the default when the rooftop has none) and the rooftop's crm
    /// <c>InboundAddress</c> (kind Sms) through <c>integration.usp_AssignInboundAddress</c>, and the step Done (ProviderRef the number SID).</item>
    /// </list>
    /// </summary>
    public async Task<ProvisioningResult> NumberAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, string? areaCode, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Number;
        const OnboardingTrack track = OnboardingTrack.SmsRooftop;
        // Plan 5 Task 8: nothing is created in a dealer-owned account (its existing objects are adopted: TwilioAdoption).
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        // Fix round 1 (M7): a NANP area code (NXX: three digits, the first 2-9).
        if (areaCode is not null && (areaCode.Length != 3 || !areaCode.All(char.IsAsciiDigit) || areaCode[0] is '0' or '1'))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "areaCode");
        if (ParentAuth() is null)
            return NotConfigured(ParentNotConfigured);
        if (!await RooftopExistsAsync(db, rooftopId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        var unit = await BrandUnitOfAsync(db, rooftopId, ct);
        if (await StepRowAsync(db, OnboardingTrack.SmsBrand, unit, OnboardingSteps.MessagingService, ct) is not { Status: OnboardingStepStatus.Done } serviceStep)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.MessagingService);
        if (await UnitConnectionAsync(db, unit, ct) is not { } connection || (ConfigValue(connection, "messagingServiceSid") ?? serviceStep.ProviderRef) is not { Length: > 0 } serviceSid)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subaccount-missing", BlockingStep: "subaccount");

        var now = EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime);
        var limit = int.Parse(await EntitlementService.ValueAsync(db, tenantId, rooftopId, EntitlementKeys.SmsNumbersPerRooftop, now, ct),
            System.Globalization.CultureInfo.InvariantCulture);
        var senders = await db.Set<ProviderSender>().AsNoTracking()
            .CountAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Sms && s.Status != ProviderSenderStatus.Disabled, ct);
        if (senders >= limit)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "numbers-per-rooftop-exceeded");
        var (auth, authProblem) = await SubaccountAuthAsync(tenantId, connection, ct);
        if (auth is null)
            return authProblem!;

        // Fix round 1 (M4): k counts every sender the rooftop ever had, Disabled ones too (senders are disabled, never deleted), so the k-th
        // number's FriendlyName is never reused for a different purchase.
        var everyNumber = await db.Set<ProviderSender>().AsNoTracking().CountAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Sms, ct);
        var name = Name(tenantId, "num" + (everyNumber + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), rooftopId);
        var stepDone = await StepRowAsync(db, track, rooftopId, action, ct) is { Status: OnboardingStepStatus.Done };
        if (!stepDone && await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.InProgress, name, null, actor, ct) is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");

        Task<ProvisioningResult.Problem> Fail(TwilioCallResult result) =>
            FailAsync(db, tenantId, action, track, rooftopId, action, result, connection.Id, actor, ct, keepStatus: stepDone);

        var numbersPath = $"/2010-04-01/Accounts/{Escape(auth.User)}/IncomingPhoneNumbers.json";
        var number = await client.FindAsync(TwilioApiHost.Api, auth, numbersPath + "?FriendlyName=" + Escape(name), "incoming_phone_numbers", FriendlyName(name), ct);
        if (number is TwilioCallResult.NotFound)
        {
            var query = "/2010-04-01/Accounts/" + Escape(auth.User) + "/AvailablePhoneNumbers/US/Local.json?SmsEnabled=true&PageSize=5"
                        + (areaCode is null ? "" : "&AreaCode=" + areaCode);
            var available = await client.GetAsync(TwilioApiHost.Api, auth, query, ct);
            if (available is not TwilioCallResult.Ok availableOk)
                return await Fail(available);
            var candidate = availableOk.Body.TryGetProperty("available_phone_numbers", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(n => TwilioProvisioningClient.Text(n, "phone_number")).FirstOrDefault(p => p is { Length: > 0 })
                : null;
            if (candidate is null)
                return await NoNumberAsync(db, tenantId, rooftopId, stepDone, actor, ct);
            number = await client.PostAsync(TwilioApiHost.Api, auth, numbersPath, [F("PhoneNumber", candidate), F("FriendlyName", name)], ct);
        }
        if (number is not TwilioCallResult.Ok bought)
            return await Fail(number);
        var numberSid = Sid(bought);
        var phone = TwilioProvisioningClient.Text(bought.Body, "phone_number") is { } raw ? ContactPoints.NormalizePhone(raw) : null;
        if (numberSid.Length == 0 || phone is null)
            return await Fail(new TwilioCallResult.Unknown());

        // The sender pool (21711 otherwise): checked, added when missing; must succeed before the sender exists.
        var poolPath = $"/v1/Services/{Escape(serviceSid)}/PhoneNumbers";
        var inPool = await client.GetAsync(TwilioApiHost.Messaging, auth, $"{poolPath}/{Escape(numberSid)}", ct);
        if (inPool is TwilioCallResult.NotFound)
        {
            inPool = await client.PostAsync(TwilioApiHost.Messaging, auth, poolPath, [F("PhoneNumberSid", numberSid)], ct);
            if (inPool is TwilioCallResult.Rejected { Code: AlreadyInServiceCode })
                inPool = new TwilioCallResult.Ok(default);
        }
        if (inPool is not TwilioCallResult.Ok)
            return await Fail(inPool);

        Guid senderId = Guid.NewGuid(), addressId = Guid.Empty;
        MessagingOnboarding? row = null;
        var collided = false;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var hasDefault = await db.Set<ProviderSender>().AnyAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Sms && s.IsDefault, ct);
            db.Add(new ProviderSender
            {
                Id = senderId, TenantId = tenantId, RooftopId = rooftopId, ConnectionId = connection.Id, Channel = ProviderChannel.Sms, Address = phone,
                IsDefault = !hasDefault, Status = ProviderSenderStatus.Active,
            });
            await db.SaveChangesAsync(ct);
            try
            {
                addressId = await AssignInboundAddressAsync(db, rooftopId, phone, ct);
            }
            catch (SqlException e) when (e.Number is 2601 or 2627)
            {
                // The whole transaction is rolled back (XACT_ABORT): no sender, no address.
                collided = true;
            }
            if (!collided)
            {
                row = stepDone
                    ? await StepRowAsync(db, track, rooftopId, action, ct)
                    : await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.Done, numberSid, null, actor, ct);
                if (row is null)
                    return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");
                await AuditAsync(db, senderId, action, rooftopId, actor, "number", ct);
                await tx.CommitAsync(ct);
            }
        }
        if (collided)
        {
            // Fix round 1 (M4): recorded on the step (ActionRequired), as any other refusal is.
            const string code = "number-already-assigned";
            LogCallFailed(logger, tenantId, action, action, code);
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var failed = stepDone
                ? await StepRowAsync(db, track, rooftopId, action, ct)
                : await SetStepAsync(db, tenantId, track, rooftopId, action, OnboardingStepStatus.ActionRequired, numberSid, code, actor, ct);
            await AuditAsync(db, failed?.Id ?? rooftopId, action, rooftopId, actor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, code, View: View(action, rooftopId, failed));
        }
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, row) with
        {
            ConnectionId = connection.Id, SenderId = senderId, InboundAddressId = addressId, Number = phone,
        });
    }

    private async Task<ProvisioningResult> NoNumberAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, bool stepDone, string actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = stepDone
            ? await StepRowAsync(db, OnboardingTrack.SmsRooftop, rooftopId, OnboardingSteps.Number, ct)
            : await SetStepAsync(db, tenantId, OnboardingTrack.SmsRooftop, rooftopId, OnboardingSteps.Number, OnboardingStepStatus.ActionRequired, null,
                "no-numbers-available", actor, ct);
        await tx.CommitAsync(ct);
        return new ProvisioningResult.Problem(ProvisioningProblemKind.ProviderRejected, "no-numbers-available", View: View(OnboardingSteps.Number, rooftopId, row));
    }

    /// <summary>Creates the rooftop's crm Sms inbound address through <c>integration.usp_AssignInboundAddress</c> in the caller's transaction (dp_platform).</summary>
    internal static async Task<Guid> AssignInboundAddressAsync(PlatformDbContext db, Guid rooftopId, string phone, CancellationToken ct)
    {
        var id = new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync(
            "EXEC integration.usp_AssignInboundAddress @RooftopId = @rooftop, @Kind = @kind, @Address = @address, @Purpose = @purpose, @InboundAddressId = @id OUTPUT",
            [
                new SqlParameter("@rooftop", SqlDbType.UniqueIdentifier) { Value = rooftopId },
                new SqlParameter("@kind", SqlDbType.NVarChar, 32) { Value = nameof(InboundAddressKind.Sms) },
                new SqlParameter("@address", SqlDbType.NVarChar, 320) { Value = phone },
                new SqlParameter("@purpose", SqlDbType.NVarChar, 40) { Value = InboundPurposes.Crm },
                id,
            ], ct);
        return (Guid)id.Value;
    }

    // ---- test send --------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>test-send</c> (the brand unit's whole SmsBrand track and the rooftop's <c>number</c> Done): queues the fixed test text (<see cref="TestSendBody"/>) to <paramref name="to"/>
    /// through the normal path, <see cref="MessageService.QueueAsync"/> as <see cref="MessagePurpose.Transactional"/>: the recipient must be a
    /// customer of the tenant with that phone number and, by <see cref="ConsentPolicy"/>, an SMS opt-in of any basis (Transactional texts
    /// accept any basis; quiet hours apply). The step goes WaitingOnProvider with ProviderRef the message id, in the same transaction; the send
    /// itself is the Workers' (outbox), and the sending gate lets exactly this message through before the channel is live (it is the step's
    /// ProviderRef). The reconciler moves the step to Done once the text is delivered.
    /// </summary>
    public async Task<ProvisioningResult> TestSendAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, string? to, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.TestSend;
        var point = string.IsNullOrWhiteSpace(to) ? null : ContactPoints.NormalizePhone(to);
        if (point is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "to");
        if (!await RooftopExistsAsync(db, rooftopId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        // Everything before test-send is Done: the brand unit's whole SmsBrand track (carrier-optout is the operator's manual confirmation) and the
        // rooftop's number. The sending gate checks the same before it lets the test text through (IChannelLiveStatus.IsOnboardingTestSendAsync).
        var unit = await BrandUnitOfAsync(db, rooftopId, ct);
        var brandRows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == unit && o.Status == OnboardingStepStatus.Done).Select(o => o.Step).ToListAsync(ct);
        if (OnboardingSteps.For(OnboardingTrack.SmsBrand).FirstOrDefault(step => !brandRows.Contains(step)) is { } blocking)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: blocking);
        if (await StepRowAsync(db, OnboardingTrack.SmsRooftop, rooftopId, OnboardingSteps.Number, ct) is not { Status: OnboardingStepStatus.Done })
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.Number);
        var customerId = await db.Set<CustomerPhone>().AsNoTracking().Where(p => p.Number == point)
            .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => (Guid?)p.CustomerId).FirstOrDefaultAsync(ct);
        if (customerId is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "test-send-no-customer");
        var rooftopName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == rooftopId).Select(r => r.Name).SingleAsync(ct);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var queued = await messages.QueueAsync(db,
            new SendMessageInput(customerId.Value, rooftopId, ContactChannel.Sms, point, null, TestSendBody(rooftopName), null, CountsAsResponse: false),
            MessagePurpose.Transactional, new HashSet<Guid> { rooftopId }, ct);
        switch (queued.Outcome)
        {
            case QueueOutcome.Queued:
                break;
            case QueueOutcome.Denied:
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, queued.Reason ?? "denied");
            case QueueOutcome.Deferred:
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, MessageService.QuietHoursReason);
            case QueueOutcome.NoSenderAddress:
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "no-sender-address");
            default:
                return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "test-send-refused");
        }
        var messageId = queued.MessageId!.Value;
        // Final fix wave (F1): a re-run on a Done step (a live channel) never takes the channel down: the step stays Done; it only follows the
        // new test text (ProviderRef, LastError test-send-pending), and the reconciler records its outcome as LastError, never a demotion.
        // Patch after re-review (N3): only while the channel is live; a Done step of a rooftop not yet live goes back to WaitingOnProvider so
        // the gate's onboarding test exemption lets the new text through.
        var wasDone = await StepRowAsync(db, OnboardingTrack.SmsRooftop, rooftopId, action, ct) is { Status: OnboardingStepStatus.Done }
                      && await new ChannelLiveStatus().IsLiveAsync(db, tenantId, rooftopId, ContactChannel.Sms, ct);
        var row = await SetStepAsync(db, tenantId, OnboardingTrack.SmsRooftop, rooftopId, action,
            wasDone ? OnboardingStepStatus.Done : OnboardingStepStatus.WaitingOnProvider, messageId.ToString("D"),
            wasDone ? OnboardingReconcilerJobHandler.TestSendPending : null, actor, ct);
        if (row is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, "step-refused");
        await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
        await AuditAsync(db, row.Id, action, rooftopId, actor, "queued", ct);
        await tx.CommitAsync(ct);
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, row) with { MessageId = messageId });
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: connection {ConnectionId}'s staged webhook key {RouteId} could not be promoted (not staged within the grace).")]
    private static partial void LogPromoteFailed(ILogger logger, Guid tenantId, Guid connectionId, Guid routeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: connection {ConnectionId}'s staged webhook key {RouteId} could not be promoted ({ExceptionType}); left pending for the reconciler.")]
    private static partial void LogPromotePending(ILogger logger, Guid tenantId, Guid connectionId, Guid routeId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: connection {ConnectionId}'s pending webhook key promotion finished: {Outcome}.")]
    private static partial void LogPendingPromotion(ILogger logger, Guid tenantId, Guid connectionId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: SMS provisioning {Action} done for unit {RooftopId}.")]
    private static partial void LogProvisioned(ILogger logger, Guid tenantId, string action, Guid? rooftopId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: SMS provisioning {Action} ({Step}) did not complete: {Reason}.")]
    private static partial void LogCallFailed(ILogger logger, Guid tenantId, string action, string step, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: onboarding step {Track}/{Step} could not be set {Status} ({Result}).")]
    private static partial void LogStepRefused(ILogger logger, Guid tenantId, OnboardingTrack track, string step, OnboardingStepStatus status, string result);
}
