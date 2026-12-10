using System.Data;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Twilio;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// SendGrid onboarding provisioning (Plan 4 Task 13, spec 7.7/7.8; operators only, U-P4-4): the actions behind
/// <c>POST /ops/tenants/{id}/onboarding/email/...</c>, mirroring <see cref="TwilioProvisioning"/>. Stateless (a singleton); every action works on
/// the caller's context with no transaction open (it opens its own short ones, never across an HTTP call) and the caller's audit actor.
/// <list type="bullet">
/// <item><c>subuser</c>: the dealer group's subuser (deterministic name <see cref="SubuserName"/>, created with the parent's IPs), its
/// subuser-scoped API key (<see cref="SubuserKeyScopes"/>: <c>mail.send</c> only, see there) and the group's <see cref="ProviderConnection"/>
/// (SendGrid, Email; Active; the key as its secret).</item>
/// <item><c>subdomain</c>: <c>{tenantSlug}.{Email:SharedParentDomain}</c> authenticated for the subuser (U-P4-5), its CNAMEs written to the
/// platform zone (<see cref="IDnsZoneClient"/>; only names under the tenant's own subdomain, <see cref="ScopedRelativeName"/>), the signed event
/// webhook configured (its public key in ConfigJson, rotated with the previous key kept for 24 h; the URL on a route key staged, then promoted
/// once SendGrid has it), the rooftops' From addresses (<see cref="ProviderSender"/>), then validated: Done, or WaitingOnProvider for the
/// reconciler while DNS propagates.</item>
/// <item><c>test-send</c>: a Transactional test email through <see cref="MessageService.QueueAsync"/>; the gate lets exactly that message
/// through before email is live.</item>
/// <item><c>own-domain</c> / <c>own-domain/verify</c>: a dealer's own domain authenticated for the subuser (CNAMEs returned for the dealer
/// to publish; nothing is written to our zone), then validated: the rooftop's (or the group's rooftops') From address moves to it.</item>
/// </list>
/// <para>
/// <b>Idempotent creates</b> (as Task 12): a per-tenant application lock (<see cref="LockResource"/>; the reconciler takes it too), intent
/// recorded first (the step InProgress), a look-up by deterministic name before every create, and an unclear write outcome
/// (<see cref="SendGridCallResult.Unknown"/>) leaves the step InProgress with <see cref="OutcomeUnknown"/>: never retried blind. The subuser
/// API key is shown by SendGrid only once, so a key found under our name whose secret never reached us (a lost reply) is deleted and a new
/// one created: there is always exactly one.
/// </para>
/// <para>
/// <b>Credentials.</b> Only the platform parent key (<see cref="MessagingProviders.SendGridParentApiKeyKey"/>, the same setting as the
/// suppression sync's; config or Key Vault, never the DB), <c>on-behalf-of</c> the subuser. Nothing here reads a connection secret: the subuser
/// key is written once (<see cref="ProviderConnectionService.PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, CancellationToken)"/>)
/// and never returned, logged or audited.
/// </para>
/// <para><b>No personal data or provider text out.</b> Step <c>LastError</c>s and logs carry reason codes only; logs never carry an address.</para>
/// <para>
/// <b>Dealer-owned accounts</b> (Plan 5 Task 9: <c>email.dealerOwnedAccount</c>, or a dealer-owned connection; <see cref="DealerOwnedAsync"/>).
/// The managed-only steps refuse first, before any provider call, with <see cref="TwilioProvisioning.AccountModeDealerOwned"/>: <c>subuser</c>
/// and <c>subdomain</c> (the shared-domain sender is never created in this mode); the dealer's account is connected by
/// <see cref="SendGridAdoption"/> instead. <c>own-domain</c> and <c>own-domain/verify</c> authenticate and validate the domain in the dealer's
/// own account with the dealer's own key (<see cref="SendGridAdoption.DealerAccountAsync"/>, read through <see cref="ConnectionSecretReader"/>,
/// refused while an operator impersonates) and no <c>on-behalf-of</c>: the parent key is never used for it, nor required. <c>test-send</c> and
/// every From address use only the dealer's own domains (<see cref="OwnDomainRequired"/> for a rooftop without one).
/// </para>
/// </summary>
public sealed partial class SendGridProvisioning(
    SendGridProvisioningClient client, ProviderConnectionService connections, ProviderWebhookRouteService routes, OnboardingService onboarding,
    MessageService messages, ConnectionSecretReader secrets, IServiceProvider services, IConfiguration configuration, TimeProvider time,
    ILogger<SendGridProvisioning> logger)
{
    public const string OutcomeUnknown = TwilioProvisioning.OutcomeUnknown;
    public const string ProviderUnavailableCode = TwilioProvisioning.ProviderUnavailableCode;
    public const string ParentNotConfigured = "sendgrid-parent-not-configured";
    public const string IpsNotConfigured = "sendgrid-ips-not-configured";
    public const string DomainNotConfigured = "email-domain-not-configured";
    public const string DnsNotConfigured = "dns-not-configured";
    public const string DnsZoneMismatch = "dns-zone-mismatch";
    public const string WebhooksNotConfigured = TwilioProvisioning.WebhooksNotConfigured;
    public const string ParentAuthFailedCode = "sendgrid-parent-auth-failed";
    public const string DnsRecordOutOfScope = "dns-record-out-of-scope";
    public const string UnexpectedDnsRecord = "sendgrid-unexpected-dns-record";
    public const string BadPublicKey = "sendgrid-bad-public-key";
    public const string WebhookUpdateFailed = "webhook-update-failed";
    public const string WebhookPromoteFailed = "webhook-promote-failed";
    public const string DomainNotVerified = "domain-not-verified";
    public const string PlatformDomainRefused = "own-domain-is-platform-domain";
    public const string DmarcMissing = "dmarc-missing";
    public const string DmarcUnavailable = "dmarc-lookup-unavailable";
    public const string ConnectionConfigInvalid = "connection-config-invalid";

    /// <summary>Plan 5 Task 9: a dealer-owned email channel sends only from the dealer's own domain; the rooftop (or the group) has none live yet.</summary>
    public const string OwnDomainRequired = "own-domain-required";
    public const string Actor = "sendgrid-provisioning";

    /// <summary>
    /// The subuser API key's scopes (ruling 5): <c>mail.send</c> only. The suppression sync (Task 11) clears unsubscribes and bounces with the
    /// <b>parent</b> key <c>on-behalf-of</c> the subuser, and webhook verification uses the public key, so nothing else ever uses the subuser
    /// key: it needs no suppression scope.
    /// </summary>
    public static readonly IReadOnlyList<string> SubuserKeyScopes = ["mail.send"];

    /// <summary>The event webhook's events (the ones <see cref="SendGridEventTranslator"/> maps; spec 7.4).</summary>
    public static readonly IReadOnlyDictionary<string, bool> WebhookEvents = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["delivered"] = true, ["bounce"] = true, ["deferred"] = true, ["dropped"] = true, ["spam_report"] = true, ["unsubscribe"] = true,
        ["group_unsubscribe"] = true, ["processed"] = false, ["open"] = false, ["click"] = false, ["group_resubscribe"] = false,
    };

    public const string SignedSettingsPath = "/v3/user/webhooks/event/settings/signed";
    public const string EventSettingsPath = "/v3/user/webhooks/event/settings";

    /// <summary>The longest domain accepted (it is stored as the step's ProviderRef).</summary>
    public const int MaxDomainLength = MessagingOnboarding.MaxProviderRefLength;

    /// <summary>The fixed subject and body of the onboarding test email (Transactional; no personal data).</summary>
    public static string TestSendSubject(string rooftopName) => $"Test email from {rooftopName}";

    public static string TestSendBody(string rooftopName) =>
        $"<p>This is a test email from {WebUtility.HtmlEncode(rooftopName)} to confirm email is set up. No reply is needed.</p>";

    /// <summary>The dealer group's deterministic subuser name: <c>dd</c> + the tenant id's 32 hex digits.</summary>
    public static string SubuserName(Guid tenantId) => "dd" + tenantId.ToString("N");

    /// <summary>The deterministic name of the subuser's sending API key.</summary>
    public static string KeyName(Guid tenantId) => "dd-" + tenantId.ToString("N") + "-send";

    /// <summary>The application-lock resource serialising a tenant's email provisioning (operator actions and the reconciler).</summary>
    public static string LockResource(Guid tenantId) => "dd-email-provisioning:" + tenantId.ToString("N");

    // ---- settings ---------------------------------------------------------------------------------------------------------------------------

    private string? ParentKey() => configuration[MessagingProviders.SendGridParentApiKeyKey] is { } k && !string.IsNullOrWhiteSpace(k) ? k.Trim() : null;

    /// <summary><see cref="MessagingProviders.EmailSharedParentDomainKey"/>, normalised, or null while unset or not a domain.</summary>
    private string? SharedParentDomain() => NormalizeDomain(configuration[MessagingProviders.EmailSharedParentDomainKey]);

    /// <summary><see cref="MessagingProviders.SendGridIpsKey"/> (an array, or one comma-separated value), or null while none is a valid IP.</summary>
    private IReadOnlyList<string>? Ips()
    {
        var section = configuration.GetSection(MessagingProviders.SendGridIpsKey);
        var raw = section.Value is { Length: > 0 } single ? single.Split(',') : section.GetChildren().Select(c => c.Value ?? "").ToArray();
        var ips = raw.Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
        return ips.Count > 0 && ips.All(v => IPAddress.TryParse(v, out _)) ? ips : null;
    }

    private IDnsZoneClient? Dns() => services.GetService<IDnsZoneClient>();

    /// <summary>
    /// A domain name, lower case, without a trailing dot: ASCII labels of letters, digits and inner hyphens (punycode <c>xn--</c> labels allowed),
    /// at least two labels, an alphabetic or punycode top-level label, at most <see cref="MaxDomainLength"/>. Null otherwise.
    /// </summary>
    public static string? NormalizeDomain(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        var domain = raw.Trim().TrimEnd('.').ToLowerInvariant();
        if (domain.Length is < 4 or > MaxDomainLength)
            return null;
        var labels = domain.Split('.');
        if (labels.Length < 2 || !labels.All(l => DomainLabel().IsMatch(l)))
            return null;
        return TopLabel().IsMatch(labels[^1]) ? domain : null;
    }

    /// <summary>Whether <paramref name="domain"/> is <paramref name="parent"/>, a subdomain of it, or one of its parents (all the platform's).</summary>
    public static bool IsPlatformDomain(string domain, string parent) =>
        domain == parent || domain.EndsWith("." + parent, StringComparison.Ordinal) || parent.EndsWith("." + domain, StringComparison.Ordinal);

    /// <summary>
    /// The zone-relative name to write for a SendGrid record <paramref name="host"/> (ruling 2), or null when it must not be written: the host must
    /// be <c>{tenantSlug}.{parent}</c> or a name under it, and its name relative to <paramref name="zone"/> must end with <c>.{tenantSlug}</c>
    /// (plus the parent's own labels below the zone when the parent is not the zone's apex) or equal it. Anything else, such as another
    /// dealer's subdomain, the parent itself or the apex, is refused. Names may carry underscores (<c>s1._domainkey</c>).
    /// </summary>
    public static string? ScopedRelativeName(string host, string tenantSlug, string parent, string zone)
    {
        if (!EmailSlugs.IsValid(tenantSlug) || string.IsNullOrWhiteSpace(host))
            return null;
        var name = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (name.Length > 253 || !name.Split('.').All(l => RecordLabel().IsMatch(l)))
            return null;
        if (parent != zone && !parent.EndsWith("." + zone, StringComparison.Ordinal))
            return null;
        var tenantDomain = tenantSlug + "." + parent;
        if (name != tenantDomain && !name.EndsWith("." + tenantDomain, StringComparison.Ordinal))
            return null;
        var relative = name[..^(zone.Length + 1)];
        var tenantRelative = parent == zone ? tenantSlug : tenantSlug + "." + parent[..^(zone.Length + 1)];
        return relative == tenantRelative || relative.EndsWith("." + tenantRelative, StringComparison.Ordinal) ? relative : null;
    }

    /// <summary>Whether <paramref name="target"/> is a plausible CNAME target (a host name).</summary>
    private static bool IsHostName(string? target) =>
        target is { Length: > 3 and <= 253 } t && t.TrimEnd('.').Split('.') is { Length: >= 2 } labels && labels.All(l => RecordLabel().IsMatch(l.ToLowerInvariant()));

    /// <summary>Whether <paramref name="publicKey"/> is a base64 DER SubjectPublicKeyInfo of a P-256 key (what SendGrid signs events with).</summary>
    public static bool IsP256PublicKey(string? publicKey)
    {
        if (string.IsNullOrWhiteSpace(publicKey) || publicKey.Length > 512)
            return false;
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey.Trim()), out _);
            return SendGridSignature.IsP256(ecdsa.ExportParameters(false).Curve);
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return false;
        }
    }

    // ---- locks, steps, audit ----------------------------------------------------------------------------------------------------------------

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

    private static ProvisioningResult.Problem NotConfigured(string code) => new(ProvisioningProblemKind.NotConfigured, code);

    internal static ProvisioningResult.Problem Busy() => new(ProvisioningProblemKind.Busy, "provisioning-busy");

    private static ProvisioningResult.Problem Conflict(string code, ProvisioningView? view = null) => new(ProvisioningProblemKind.Conflict, code, View: view);

    private static Task<MessagingOnboarding?> StepRowAsync(PlatformDbContext db, OnboardingTrack track, Guid? rooftopId, string step, CancellationToken ct) =>
        db.Set<MessagingOnboarding>().AsNoTracking().SingleOrDefaultAsync(o => o.Track == track && o.RooftopId == rooftopId && o.Step == step, ct);

    private static async Task<bool> RooftopExistsAsync(PlatformDbContext db, Guid rooftopId, CancellationToken ct) =>
        rooftopId != Guid.Empty && await db.Set<Rooftop>().AnyAsync(r => r.Id == rooftopId, ct);

    /// <summary>The group's SendGrid email connection: the tenant-level, non-disabled one, Active first, newest first.</summary>
    public static Task<ProviderConnection?> GroupConnectionAsync(PlatformDbContext db, CancellationToken ct) =>
        db.Set<ProviderConnection>().AsNoTracking()
            .Where(c => c.Provider == ProviderKind.SendGrid && c.Channel == ProviderChannel.Email && c.RooftopId == null && c.Status != ProviderConnectionStatus.Disabled)
            .OrderBy(c => c.Status == ProviderConnectionStatus.Active ? 0 : 1).ThenByDescending(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(ct);

    /// <summary>A connection's parsed config (by its ownership: a dealer-owned one has no subuser), or null.</summary>
    public static SendGridConnectionConfig? Config(ProviderConnection connection)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(connection.ConfigJson) ? "{}" : connection.ConfigJson);
            return SendGridConnectionConfig.TryParse(document.RootElement, connection.Ownership);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Plan 5 Task 9: whether the tenant's email channel is the dealer's own SendGrid account, by the one shared rule
    /// (<see cref="ProviderConnectionService.IsDealerOwnedAsync"/>: a non-disabled dealer-owned email connection; with no email connection
    /// yet, the entitlement).
    /// </summary>
    public Task<bool> DealerOwnedAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct) =>
        ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, ProviderChannel.Email, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);

    /// <summary>
    /// Review fix round 1: in dealer-owned mode the dealer's account must be connected first (<see cref="SendGridAdoption.ConnectedAsync"/>):
    /// 409 <see cref="SendGridAdoption.NotConnected"/> otherwise, so no own-domain step or test email runs ahead of the connect action (and its
    /// refusals, such as an EU-region account).
    /// </summary>
    private static async Task<ProvisioningResult.Problem?> NotConnectedAsync(PlatformDbContext db, CancellationToken ct) =>
        await SendGridAdoption.ConnectedAsync(db, ct) ? null : new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, SendGridAdoption.NotConnected);

    private static ProvisioningResult.Problem DealerOwnedRefused() => new(ProvisioningProblemKind.Conflict, TwilioProvisioning.AccountModeDealerOwned);

    /// <summary>The account an email action calls and how: the key, and the <c>on-behalf-of</c> subuser (null for a dealer's own account).</summary>
    private sealed record Account(ProviderConnection Connection, string Key, string? OnBehalfOf);

    /// <summary>
    /// The group's account: for a dealer-owned channel the dealer's own (<see cref="SendGridAdoption.DealerAccountAsync"/>: its key, no
    /// <c>on-behalf-of</c>); otherwise the platform subuser (<paramref name="parentKey"/> on-behalf-of the connection's subuser; 409
    /// <c>onboarding-out-of-order</c> at <c>subuser</c> while there is none).
    /// </summary>
    private async Task<(Account? Account, ProvisioningResult.Problem? Problem)> AccountAsync(
        PlatformDbContext db, Guid tenantId, bool dealerOwned, string? parentKey, CancellationToken ct)
    {
        if (dealerOwned)
        {
            var (dealer, problem) = await SendGridAdoption.DealerAccountAsync(db, tenantId, secrets, ct);
            return dealer is null ? (null, problem) : (new Account(dealer.Connection, dealer.Key, null), null);
        }
        if (parentKey is null)
            return (null, NotConfigured(ParentNotConfigured));
        if (await GroupConnectionAsync(db, ct) is not { Ownership: ConnectionOwnership.Platform } connection
            || Config(connection) is not { Subuser: { } subuser })
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.Subuser));
        return (new Account(connection, parentKey, subuser), null);
    }

    /// <summary>
    /// Plan 5 Task 9: whether a whole own-domain track (the group's <c>EmailGroupDomain</c> or any rooftop's <c>EmailRooftopDomain</c>) is Done,
    /// so a dealer-owned group has a domain of its own to send from.
    /// </summary>
    public static async Task<bool> OwnDomainLiveAsync(PlatformDbContext db, CancellationToken ct)
    {
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => (o.Track == OnboardingTrack.EmailGroupDomain || o.Track == OnboardingTrack.EmailRooftopDomain) && o.Status == OnboardingStepStatus.Done)
            .Select(o => new { o.Track, o.RooftopId, o.Step }).ToListAsync(ct);
        return rows.GroupBy(o => (o.Track, o.RooftopId))
            .Any(unit => OnboardingSteps.For(unit.Key.Track).All(step => unit.Any(o => o.Step == step)));
    }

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

    internal static ProvisioningView View(string action, Guid? rooftopId, MessagingOnboarding? row) =>
        new(action, rooftopId, row?.Step, row?.Status.ToString(), row?.ProviderRef, row?.LastError);

    /// <summary>The <c>Ops:ProvisionEmail</c> audit row: the operator (or system name), the action, the unit and the outcome code. Nothing else.</summary>
    internal static Task AuditAsync(PlatformDbContext db, Guid entityId, string action, Guid? rooftopId, string actor, string outcome, CancellationToken ct) =>
        AuditAsync(db, nameof(MessagingOnboarding), entityId, action, rooftopId, actor, outcome, ct);

    /// <summary>As the other overload, on an entity of type <paramref name="entityType"/> (its id is <paramref name="entityId"/>).</summary>
    internal static Task AuditAsync(
        PlatformDbContext db, string entityType, Guid entityId, string action, Guid? rooftopId, string actor, string outcome, CancellationToken ct) =>
        db.AuditActionAsync(entityType, entityId, AuditSettings.OpsPrefix + "ProvisionEmail",
            JsonSerializer.Serialize(new { Operator = actor, Action = action, RooftopId = rooftopId, Outcome = outcome }, AuditSettings.Json), ct);

    /// <summary>A failed SendGrid call as (problem kind, step status, reason code).</summary>
    private static (ProvisioningProblemKind Kind, OnboardingStepStatus Status, string Code) Classify(SendGridCallResult result) => result switch
    {
        SendGridCallResult.Unavailable => (ProvisioningProblemKind.ProviderUnavailable, OnboardingStepStatus.InProgress, ProviderUnavailableCode),
        SendGridCallResult.AuthFailed => (ProvisioningProblemKind.ProviderAuthFailed, OnboardingStepStatus.ActionRequired, ParentAuthFailedCode),
        SendGridCallResult.Rejected rejected => (ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired, SendGridProvisioningClient.ReasonCode(rejected)),
        SendGridCallResult.NotFound => (ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired, "sendgrid-not-found"),
        _ => (ProvisioningProblemKind.ProviderUnknown, OnboardingStepStatus.InProgress, OutcomeUnknown),
    };

    /// <summary>Records a failed SendGrid call on the step (see <see cref="Classify"/>); with <paramref name="keepStatus"/> (a Done step re-run) the step is left as it is.</summary>
    private Task<ProvisioningResult.Problem> FailAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string step, SendGridCallResult result, string actor,
        CancellationToken ct, bool keepStatus = false)
    {
        var (kind, status, code) = Classify(result);
        return FailCodeAsync(db, tenantId, action, track, rooftopId, step, kind, status, code, actor, ct, keepStatus);
    }

    private async Task<ProvisioningResult.Problem> FailCodeAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string step, ProvisioningProblemKind kind,
        OnboardingStepStatus status, string code, string actor, CancellationToken ct, bool keepStatus = false)
    {
        LogCallFailed(logger, tenantId, action, step, code);
        db.ChangeTracker.Clear();
        MessagingOnboarding? row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            row = keepStatus
                ? await StepRowAsync(db, track, rooftopId, step, ct)
                : await SetStepAsync(db, tenantId, track, rooftopId, step, status, null, code, actor, ct);
            await AuditAsync(db, row?.Id ?? rooftopId ?? tenantId, action, rooftopId, actor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
        }
        return new ProvisioningResult.Problem(kind, code, View: View(action, rooftopId, row));
    }

    /// <summary>Records the step's new state (scheduling the reconciler when it waits), with the audit row and <paramref name="alsoInTransaction"/>, in one transaction.</summary>
    private async Task<ProvisioningResult> FinishAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string step, OnboardingStepStatus status,
        string? providerRef, string actor, CancellationToken ct, Func<Task>? alsoInTransaction = null, string? lastError = null)
    {
        MessagingOnboarding? row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            row = await SetStepAsync(db, tenantId, track, rooftopId, step, status, providerRef, lastError, actor, ct);
            if (row is null)
                return Conflict("step-refused");
            if (alsoInTransaction is not null)
                await alsoInTransaction();
            if (status == OnboardingStepStatus.WaitingOnProvider)
                await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
            await AuditAsync(db, row.Id, action, rooftopId, actor, lastError is null ? status.ToString() : status + ":" + lastError, ct);
            await tx.CommitAsync(ct);
        }
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, row));
    }

    // ---- subuser --------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>subuser</c>: the dealer group's subuser (found by <see cref="SubuserName"/> or created with <see cref="MessagingProviders.SendGridIpsKey"/>;
    /// its account email is <c>{subuser}@{shared parent domain}</c> and its password random and discarded: it is only ever used through the
    /// parent key <c>on-behalf-of</c>), its API key (<see cref="KeyName"/>, scopes <see cref="SubuserKeyScopes"/>), and in one transaction the
    /// group's connection (SendGrid, Email; config <c>{subuser, region}</c>), the key as its secret, the connection Active and the step Done
    /// (ProviderRef the subuser name). A group that already has its connection: returned as it is.
    /// </summary>
    public async Task<ProvisioningResult> SubuserAsync(PlatformDbContext db, Guid tenantId, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Subuser;
        const OnboardingTrack track = OnboardingTrack.EmailGroup;
        // Plan 5 Task 7: a dealer-owned email channel has no platform subuser (the dealer's own account is connected instead). Plan 5 Task 9:
        // the entitlement or a dealer-owned connection.
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        if (ParentKey() is not { } parentKey)
            return NotConfigured(ParentNotConfigured);
        if (Ips() is not { } ips)
            return NotConfigured(IpsNotConfigured);
        if (SharedParentDomain() is not { } parent)
            return NotConfigured(DomainNotConfigured);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();

        var username = SubuserName(tenantId);
        var current = await StepRowAsync(db, track, null, action, ct);
        // Fix round 1 (M2): a group connection that already holds a key is never re-keyed here (the key delete below would take its live key
        // away). One whose config does not parse is refused before any SendGrid call: an operator fixes or disables it first.
        var existing = await GroupConnectionAsync(db, ct);
        if (existing is { SecretVersion: > 0 } && Config(existing) is null)
            return Conflict(ConnectionConfigInvalid);
        if (existing is { SecretVersion: > 0 } && Config(existing) is { } existingConfig)
        {
            if (current is not { Status: OnboardingStepStatus.Done })
                return await FinishAsync(db, tenantId, action, track, null, action, OnboardingStepStatus.Done, existingConfig.Subuser, actor, ct) is ProvisioningResult.Ok ok
                    ? new ProvisioningResult.Ok(ok.View with { ConnectionId = existing.Id })
                    : Conflict("step-refused");
            return new ProvisioningResult.Ok(View(action, null, current) with { ConnectionId = existing.Id });
        }

        // Intent first: the step is InProgress (with the subuser's name) before anything is created at SendGrid.
        if (await SetStepAsync(db, tenantId, track, null, action, OnboardingStepStatus.InProgress, username, null, actor, ct) is null)
            return Conflict("step-refused");

        Task<ProvisioningResult.Problem> Fail(SendGridCallResult result) => FailAsync(db, tenantId, action, track, null, action, result, actor, ct);

        var found = await client.GetAsync(parentKey, null, "/v3/subusers?limit=10&username=" + Uri.EscapeDataString(username), ct);
        if (found is SendGridCallResult.Ok list && list.Body.ValueKind == JsonValueKind.Array)
        {
            if (!list.Body.EnumerateArray().Any(u => SendGridProvisioningClient.Text(u, "username") == username))
            {
                var created = await client.PostAsync(parentKey, null, "/v3/subusers",
                    new { username, email = username + "@" + parent, password = NewPassword(), ips }, ct);
                if (created is not SendGridCallResult.Ok)
                    return await Fail(created);
            }
        }
        else
            return await Fail(found is SendGridCallResult.Ok ? new SendGridCallResult.Unavailable() : found);

        // The key: one found under our name was created by a call whose reply we lost (its secret never reached us), so it is deleted first.
        var keyName = KeyName(tenantId);
        var keys = await client.GetAsync(parentKey, username, "/v3/api_keys?limit=100", ct);
        if (keys is not SendGridCallResult.Ok keyList || !keyList.Body.TryGetProperty("result", out var keyItems) || keyItems.ValueKind != JsonValueKind.Array)
            return await Fail(keys is SendGridCallResult.Ok ? new SendGridCallResult.Unavailable() : keys);
        foreach (var stale in keyItems.EnumerateArray().Where(k => SendGridProvisioningClient.Text(k, "name") == keyName).ToList())
        {
            var id = SendGridProvisioningClient.Id(stale, "api_key_id");
            if (string.IsNullOrEmpty(id))
                continue;
            var deleted = await client.DeleteAsync(parentKey, username, "/v3/api_keys/" + Uri.EscapeDataString(id), ct);
            if (deleted is not (SendGridCallResult.Ok or SendGridCallResult.NotFound))
                return await Fail(deleted);
        }
        var newKey = await client.PostAsync(parentKey, username, "/v3/api_keys", new { name = keyName, scopes = SubuserKeyScopes }, ct);
        if (newKey is not SendGridCallResult.Ok keyOk)
            return await Fail(newKey);
        var apiKey = SendGridProvisioningClient.Text(keyOk.Body, "api_key");
        if (apiKey is not { Length: >= 10 and <= ProviderConnectionService.MaxCredentialLength } || apiKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return await Fail(new SendGridCallResult.Unknown());

        Guid connectionId;
        MessagingOnboarding? row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            using var config = JsonDocument.Parse(JsonSerializer.Serialize(new { subuser = username, region = nameof(SendGridRegion.Global) }));
            if (await connections.CreateAsync(db, tenantId, null, ProviderKind.SendGrid, ProviderChannel.Email, config.RootElement, ct) is not ConnectionWriteResult.Ok created)
                return Conflict("connection-create-refused");
            connectionId = created.ConnectionId;
            if (await connections.PutSecretAsync(db, tenantId, connectionId, new ProviderCredentials(null, null, null, apiKey), actor, ct) is not ConnectionWriteResult.Ok)
                return Conflict("connection-secret-refused");
            var activated = await connections.SetStatusAsync(db, connectionId, ProviderConnectionStatus.Active, null, ct);
            if (activated is ConnectionWriteResult.Conflict)
                return Conflict("connection-active-exists");
            if (activated is not ConnectionWriteResult.Ok)
                return Conflict("connection-activate-refused");
            row = await SetStepAsync(db, tenantId, track, null, action, OnboardingStepStatus.Done, username, null, actor, ct);
            if (row is null)
                return Conflict("step-refused");
            await AuditAsync(db, row.Id, action, null, actor, "subuser", ct);
            await tx.CommitAsync(ct);
        }
        LogProvisioned(logger, tenantId, action, null);
        return new ProvisioningResult.Ok(View(action, null, row) with { ConnectionId = connectionId });
    }

    /// <summary>A random 40-character password with every character class SendGrid asks for (never stored, logged or shown).</summary>
    private static string NewPassword() =>
        "Aa1!" + RandomNumberGenerator.GetString("ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!#%+-=?@^_", 36);

    // ---- domain authentication helpers --------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The account's authenticated domain <paramref name="domain"/>: found in its list, else created (automatic security: CNAMEs only). The
    /// account is the subuser (<paramref name="key"/> the parent key, <paramref name="onBehalfOf"/> the subuser) or, Plan 5 Task 9, a dealer's
    /// own account (its own key, <paramref name="onBehalfOf"/> null).
    /// </summary>
    private async Task<SendGridCallResult> EnsureDomainAsync(string key, string? onBehalfOf, string domain, CancellationToken ct)
    {
        var found = await FindDomainAsync(key, onBehalfOf, domain, ct);
        if (found is not SendGridCallResult.NotFound)
            return found;
        return await client.PostAsync(key, onBehalfOf, "/v3/whitelabel/domains",
            new { domain, automatic_security = true, custom_spf = false, @default = false }, ct);
    }

    /// <summary>
    /// The account's authenticated domain named <paramref name="domain"/> (<c>Ok</c> with it), <c>NotFound</c>, or the failing call's result
    /// (the account as in <see cref="EnsureDomainAsync"/>).
    /// </summary>
    public async Task<SendGridCallResult> FindDomainAsync(string key, string? onBehalfOf, string domain, CancellationToken ct)
    {
        var list = await client.GetAsync(key, onBehalfOf, "/v3/whitelabel/domains?limit=50&domain=" + Uri.EscapeDataString(domain), ct);
        if (list is SendGridCallResult.NotFound)
            return list;
        if (list is not SendGridCallResult.Ok ok)
            return list;
        if (ok.Body.ValueKind != JsonValueKind.Array)
            return new SendGridCallResult.Unavailable();
        foreach (var item in ok.Body.EnumerateArray())
            if (string.Equals(SendGridProvisioningClient.Text(item, "domain"), domain, StringComparison.OrdinalIgnoreCase))
                return new SendGridCallResult.Ok(item.Clone());
        return new SendGridCallResult.NotFound();
    }

    /// <summary>
    /// The records of a domain authentication's <c>dns</c> object (host, type, data, and SendGrid's per-record <c>valid</c>), in name order; null when
    /// it has none or one is malformed.
    /// </summary>
    private static List<DnsRecordView>? Records(JsonElement domain)
    {
        if (domain.ValueKind != JsonValueKind.Object || !domain.TryGetProperty("dns", out var dns) || dns.ValueKind != JsonValueKind.Object)
            return null;
        var records = new List<DnsRecordView>();
        foreach (var member in dns.EnumerateObject().OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            var host = SendGridProvisioningClient.Text(member.Value, "host");
            var type = SendGridProvisioningClient.Text(member.Value, "type");
            var data = SendGridProvisioningClient.Text(member.Value, "data");
            if (host is null || type is null || data is null)
                return null;
            records.Add(new DnsRecordView(host.Trim().TrimEnd('.').ToLowerInvariant(), type.Trim().ToLowerInvariant(), data.Trim().TrimEnd('.').ToLowerInvariant(),
                SendGridProvisioningClient.Flag(member.Value, "valid")));
        }
        return records.Count > 0 ? records : null;
    }

    /// <summary>Validates the domain authentication <paramref name="domainId"/> (the account as in <see cref="EnsureDomainAsync"/>): true when SendGrid says it is valid.</summary>
    public async Task<(SendGridCallResult Result, bool Valid)> ValidateAsync(string key, string? onBehalfOf, string domainId, CancellationToken ct)
    {
        var result = await client.PostAsync(key, onBehalfOf, $"/v3/whitelabel/domains/{Uri.EscapeDataString(domainId)}/validate", new { }, ct);
        return (result, result is SendGridCallResult.Ok ok && SendGridProvisioningClient.Flag(ok.Body, "valid"));
    }

    // ---- From addresses -----------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The From address of each of <paramref name="rooftops"/> (spec 7.8): <c>{rooftopSlug}@{domain}</c>, where the domain is the rooftop's own
    /// domain once its <c>EmailRooftopDomain/live</c> is Done, else the group's own domain once <c>EmailGroupDomain/live</c> is Done, else the
    /// group's subdomain <c>{tenantSlug}.{parent}</c>. <paramref name="becomingLive"/> counts one unit's own domain as live already (the
    /// verify action computes before it commits). Ensures the slugs, so it runs outside a transaction.
    /// <para>
    /// Plan 5 Task 9: with <paramref name="ownDomainOnly"/> (a dealer-owned channel) the shared subdomain is never used: a rooftop with no live
    /// own domain (its own or the group's) gets no address, so no sender is made or moved for it.
    /// </para>
    /// </summary>
    private static async Task<Dictionary<Guid, string>> SenderAddressesAsync(
        PlatformDbContext db, Guid tenantId, string? parent, IReadOnlyList<Guid> rooftops, (Guid? RooftopId, string Domain)? becomingLive, bool ownDomainOnly,
        CancellationToken ct)
    {
        var tenantSlug = await EmailSlugs.EnsureTenantSlugAsync(db, tenantId, ct);
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.EmailGroupDomain || o.Track == OnboardingTrack.EmailRooftopDomain).ToListAsync(ct);
        string? LiveDomain(OnboardingTrack track, Guid? unit)
        {
            if (becomingLive is { } b && b.RooftopId == unit)
                return b.Domain;
            // Final fix wave (T9): the whole own-domain track Done (as the sending gate reads it), not just its live step.
            return OnboardingSteps.For(track).All(step => rows.Any(o => o.Track == track && o.RooftopId == unit && o.Step == step && o.Status == OnboardingStepStatus.Done))
                ? rows.FirstOrDefault(o => o.Track == track && o.RooftopId == unit && o.Step == OnboardingSteps.DomainRequested)?.ProviderRef
                : null;
        }

        var group = LiveDomain(OnboardingTrack.EmailGroupDomain, null) ?? (ownDomainOnly || parent is null ? null : tenantSlug + "." + parent);
        var addresses = new Dictionary<Guid, string>();
        foreach (var rooftopId in rooftops)
        {
            if ((LiveDomain(OnboardingTrack.EmailRooftopDomain, rooftopId) ?? group) is not { } domain)
                continue;
            var slug = await EmailSlugs.EnsureRooftopSlugAsync(db, tenantId, rooftopId, ct);
            addresses[rooftopId] = slug + "@" + domain;
        }
        return addresses;
    }

    /// <summary>
    /// Makes each rooftop's default Active email sender on <paramref name="connectionId"/> send from its address (creating it, the default when
    /// the rooftop has none, or moving its address). The crm InboundAddress stays the Reply-To and routing truth (spec 7.8): it is not touched.
    /// In the caller's transaction.
    /// </summary>
    private static async Task ApplySendersAsync(PlatformDbContext db, Guid tenantId, Guid connectionId, IReadOnlyDictionary<Guid, string> addresses, CancellationToken ct)
    {
        foreach (var (rooftopId, address) in addresses)
        {
            var senders = await db.Set<ProviderSender>()
                .Where(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Email && s.Status == ProviderSenderStatus.Active && s.ConnectionId == connectionId)
                .OrderByDescending(s => s.IsDefault).ThenBy(s => s.CreatedAt).ThenBy(s => s.Id).ToListAsync(ct);
            if (senders.FirstOrDefault() is { } sender)
            {
                if (!string.Equals(sender.Address, address, StringComparison.Ordinal))
                    sender.Address = address;
            }
            else
            {
                var hasDefault = await db.Set<ProviderSender>().AnyAsync(s => s.RooftopId == rooftopId && s.Channel == ProviderChannel.Email && s.IsDefault, ct);
                db.Add(new ProviderSender
                {
                    TenantId = tenantId, RooftopId = rooftopId, ConnectionId = connectionId, Channel = ProviderChannel.Email, Address = address,
                    IsDefault = !hasDefault, Status = ProviderSenderStatus.Active,
                });
            }
        }
        await db.SaveChangesAsync(ct);
    }

    private static Task<List<Guid>> RooftopsAsync(PlatformDbContext db, CancellationToken ct) =>
        db.Set<Rooftop>().AsNoTracking().OrderBy(r => r.Name).ThenBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);

    // ---- subdomain ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>subdomain</c> (subuser Done): <c>{tenantSlug}.{parent}</c> authenticated for the subuser (found or created), every returned CNAME
    /// checked to lie under the tenant's own subdomain (<see cref="ScopedRelativeName"/>; one that does not: ActionRequired
    /// <see cref="DnsRecordOutOfScope"/> and nothing written) and then upserted in the zone; the signed event webhook configured
    /// (<see cref="ConfigureWebhookAsync"/>); every rooftop's From address set; then validated: Done (ProviderRef the domain id), or
    /// WaitingOnProvider with the reconciler scheduled while DNS propagates. A Done step may be re-run (records re-upserted, webhook
    /// re-configured, From addresses refreshed): a failed webhook update leaves it Done with <see cref="WebhookUpdateFailed"/> and the old route
    /// key active.
    /// </summary>
    public async Task<ProvisioningResult> SubdomainAsync(PlatformDbContext db, Guid tenantId, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Subdomain;
        const OnboardingTrack track = OnboardingTrack.EmailGroup;
        // Plan 5 Task 9: a dealer-owned channel sends only from the dealer's own domain; the shared subdomain is never set up for it.
        if (await DealerOwnedAsync(db, tenantId, ct))
            return DealerOwnedRefused();
        if (ParentKey() is not { } parentKey)
            return NotConfigured(ParentNotConfigured);
        if (SharedParentDomain() is not { } parent)
            return NotConfigured(DomainNotConfigured);
        if (Dns() is not { } dns)
            return NotConfigured(DnsNotConfigured);
        var zone = (dns.ZoneName ?? "").Trim().TrimEnd('.').ToLowerInvariant();
        if (parent != zone && !parent.EndsWith("." + zone, StringComparison.Ordinal))
            return NotConfigured(DnsZoneMismatch);
        if (MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]) is not { } baseUrl)
            return NotConfigured(WebhooksNotConfigured);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        if (await StepRowAsync(db, track, null, OnboardingSteps.Subuser, ct) is not { Status: OnboardingStepStatus.Done }
            || await GroupConnectionAsync(db, ct) is not { Ownership: ConnectionOwnership.Platform } connection || Config(connection) is not { Subuser: { } subuser })
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.Subuser);
        var wasDone = await StepRowAsync(db, track, null, action, ct) is { Status: OnboardingStepStatus.Done };
        var tenantSlug = await EmailSlugs.EnsureTenantSlugAsync(db, tenantId, ct);
        var domain = tenantSlug + "." + parent;
        if (!wasDone && await SetStepAsync(db, tenantId, track, null, action, OnboardingStepStatus.InProgress, null, null, actor, ct) is null)
            return Conflict("step-refused");

        Task<ProvisioningResult.Problem> Fail(SendGridCallResult result) => FailAsync(db, tenantId, action, track, null, action, result, actor, ct, keepStatus: wasDone);

        var authenticated = await EnsureDomainAsync(parentKey, subuser, domain, ct);
        if (authenticated is not SendGridCallResult.Ok domainOk)
            return await Fail(authenticated);
        var domainId = SendGridProvisioningClient.Id(domainOk.Body, "id");
        var records = Records(domainOk.Body);
        if (string.IsNullOrEmpty(domainId) || domainId.Length > MessagingOnboarding.MaxProviderRefLength || records is null)
            return await Fail(new SendGridCallResult.Unknown());

        // Ruling 2: every name is checked before anything is written; one name outside the tenant's subdomain refuses them all.
        var writes = new List<(string Relative, string Target)>();
        foreach (var record in records)
        {
            var relative = record.Type == "cname" && IsHostName(record.Data) ? ScopedRelativeName(record.Host, tenantSlug, parent, zone) : null;
            if (relative is null)
                return wasDone
                    ? await KeepDoneAsync(db, tenantId, ProvisioningProblemKind.ProviderRejected, DnsRecordOutOfScope, actor, ct)
                    : await FailCodeAsync(db, tenantId, action, track, null, action, ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired,
                        DnsRecordOutOfScope, actor, ct);
            writes.Add((relative, record.Data));
        }
        foreach (var (relative, target) in writes)
        {
            try
            {
                await dns.UpsertCnameAsync(relative, target, ct);
            }
            catch (DnsZoneException e)
            {
                return wasDone
                    ? await KeepDoneAsync(db, tenantId, ProvisioningProblemKind.ProviderUnavailable, e.Code, actor, ct)
                    : await FailCodeAsync(db, tenantId, action, track, null, action, ProvisioningProblemKind.ProviderUnavailable, OnboardingStepStatus.InProgress,
                        e.Code, actor, ct);
            }
        }

        if (await ConfigureWebhookAsync(db, tenantId, connection.Id, subuser, parentKey, baseUrl, wasDone, actor, ct) is { } webhookProblem)
            return webhookProblem;

        var addresses = await SenderAddressesAsync(db, tenantId, parent, await RooftopsAsync(db, ct), null, false, ct);
        Func<Task> senders = () => ApplySendersAsync(db, tenantId, connection.Id, addresses, ct);
        if (wasDone)
            return await FinishAsync(db, tenantId, action, track, null, action, OnboardingStepStatus.Done, domainId, actor, ct, senders);

        var (validation, valid) = await ValidateAsync(parentKey, subuser, domainId, ct);
        if (validation is SendGridCallResult.Rejected or SendGridCallResult.AuthFailed or SendGridCallResult.NotFound)
            return await Fail(validation);
        return await FinishAsync(db, tenantId, action, track, null, action, valid ? OnboardingStepStatus.Done : OnboardingStepStatus.WaitingOnProvider,
            domainId, actor, ct, senders);
    }

    /// <summary>
    /// The subuser's signed event webhook (spec 7.4), signing first so the key is stored before any event can reach the new URL:
    /// <list type="number">
    /// <item>signing enabled (<see cref="SignedSettingsPath"/>; an unclear outcome is read back); SendGrid's public key must be a P-256 key. When
    /// it differs from the stored one, the stored one becomes <c>previousEventWebhookPublicKey</c> with <c>previousEventWebhookPublicKeyRetiredAt</c>
    /// = now (carried requirement 1: signed events in flight keep verifying for 24 h), then the new one is stored;</item>
    /// <item>a route key staged (it already routes; the active one stays active), the webhook URL <c>{base}/webhooks/sendgrid/{key}/events</c> set
    /// with the events (an unclear outcome is read back and compared), and the staged key promoted only once SendGrid has the URL.</item>
    /// </list>
    /// Null when done. On a Done step (<paramref name="wasDone"/>) a failure leaves the step Done with <see cref="WebhookUpdateFailed"/> and the old
    /// key active; otherwise the usual failure handling. A staged key that can no longer be promoted (SQL 50044) is handled as in Task 12.
    /// </summary>
    private async Task<ProvisioningResult.Problem?> ConfigureWebhookAsync(
        PlatformDbContext db, Guid tenantId, Guid connectionId, string subuser, string parentKey, string baseUrl, bool wasDone, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.Subdomain;
        Task<ProvisioningResult.Problem> Failed(SendGridCallResult result, ProvisioningProblemKind? kind = null, string? code = null)
        {
            if (wasDone)
                return KeepDoneAsync(db, tenantId, kind ?? Classify(result).Kind, WebhookUpdateFailed, actor, ct);
            return code is null
                ? FailAsync(db, tenantId, action, OnboardingTrack.EmailGroup, null, action, result, actor, ct)
                : FailCodeAsync(db, tenantId, action, OnboardingTrack.EmailGroup, null, action, kind ?? ProvisioningProblemKind.ProviderUnknown,
                    OnboardingStepStatus.InProgress, code, actor, ct);
        }

        var signed = await client.PatchAsync(parentKey, subuser, SignedSettingsPath, new { enabled = true }, ct);
        if (signed is SendGridCallResult.Unknown)
            signed = await client.GetAsync(parentKey, subuser, SignedSettingsPath, ct);
        if (signed is not SendGridCallResult.Ok signedOk)
            return await Failed(signed);
        var publicKey = SendGridProvisioningClient.Text(signedOk.Body, "public_key")?.Trim();
        if (!IsP256PublicKey(publicKey))
            return await Failed(new SendGridCallResult.Unknown(), ProvisioningProblemKind.ProviderUnknown, BadPublicKey);
        await RotatePublicKeyAsync(db, connectionId, publicKey!, ct);

        // Final fix wave (F6): a key staged by an earlier run that SendGrid already has but that was never promoted is promoted first (when
        // SendGrid still carries it), before a new key is staged.
        var step = await StepRowAsync(db, OnboardingTrack.EmailGroup, null, action, ct);
        if (WebhookPromotion.Read(step?.ConfigJson) is not null)
        {
            var outcome = await WebhookPromotion.FinishAsync(db, onboarding, routes, tenantId, OnboardingTrack.EmailGroup, null, action, connectionId,
                ProviderKind.SendGrid,
                async c => await client.GetAsync(parentKey, subuser, EventSettingsPath, c) is SendGridCallResult.Ok read
                    ? (true, SendGridProvisioningClient.Text(read.Body, "url")) : (false, null),
                ProviderWebhookRouteService.RetiredGrace(configuration), time.GetUtcNow().UtcDateTime, actor, ct);
            LogPendingPromotion(logger, tenantId, connectionId, outcome.ToString());
            db.ChangeTracker.Clear();
        }

        (Guid Id, string Key) staged;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            staged = await routes.StageAsync(db, tenantId, connectionId, ProviderKind.SendGrid, ct);
            await tx.CommitAsync(ct);
        }
        var url = baseUrl + SendGridEmailProvider.EventsPath(staged.Key);
        var settings = new Dictionary<string, object> { ["enabled"] = true, ["url"] = url };
        foreach (var (name, on) in WebhookEvents)
            settings[name] = on;
        var updated = await client.PatchAsync(parentKey, subuser, EventSettingsPath, settings, ct);
        if (updated is SendGridCallResult.Unknown)
        {
            // Maybe applied: a read decides. The new URL confirmed counts as success; anything else as not applied.
            var read = await client.GetAsync(parentKey, subuser, EventSettingsPath, ct);
            if (read is SendGridCallResult.Ok readOk && SendGridProvisioningClient.Text(readOk.Body, "url") == url)
                updated = read;
        }
        if (updated is not SendGridCallResult.Ok)
            return await Failed(updated);
        try
        {
            // The test seam runs inside the try, so a test can fail the promotion (F6).
            if (BeforePromote is { } hook)
                await hook(staged.Id);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.SendGrid, staged.Id, ct, ProviderWebhookRouteService.RetiredGrace(configuration));
            await tx.CommitAsync(ct);
        }
        catch (SqlException e) when (e.Number == 50044)
        {
            db.ChangeTracker.Clear();
            LogPromoteFailed(logger, tenantId, connectionId, staged.Id);
            if (wasDone)
                return await KeepDoneAsync(db, tenantId, ProvisioningProblemKind.Conflict, WebhookUpdateFailed, actor, ct);
            return await FailCodeAsync(db, tenantId, action, OnboardingTrack.EmailGroup, null, action, ProvisioningProblemKind.Conflict,
                OnboardingStepStatus.ActionRequired, WebhookPromoteFailed, actor, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Final fix wave (F6): any other promotion failure. SendGrid has the staged key's URL (it routes for the grace), so it is recorded for
            // the reconciler (or the next re-run) to promote: LastError webhook-promote-pending, the staged key in the step's ConfigJson.
            db.ChangeTracker.Clear();
            LogPromotePending(logger, tenantId, connectionId, staged.Id, e.GetType().Name);
            var row = await WebhookPromotion.RecordPendingAsync(db, onboarding, tenantId, OnboardingTrack.EmailGroup, null, action,
                wasDone ? OnboardingStepStatus.Done : OnboardingStepStatus.ActionRequired, null, staged, time.GetUtcNow().UtcDateTime, actor,
                rowId => AuditAsync(db, rowId, action, null, actor, "failed:" + WebhookPromotion.PendingCode, ct), ct);
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhookPromotion.PendingCode, View: View(action, null, row));
        }
        return null;
    }

    /// <summary>Test seam: awaited between the webhook URL update and the promotion, with the staged key's row id.</summary>
    internal Func<Guid, Task>? BeforePromote { get; set; }

    /// <summary>
    /// Stores SendGrid's event webhook key in the connection's ConfigJson (carried requirement 1). A changed key: the stored one moves to
    /// <c>previousEventWebhookPublicKey</c> with <c>previousEventWebhookPublicKeyRetiredAt</c> (now, ISO 8601 UTC) first, so events signed with
    /// it keep verifying for <see cref="SendGridConnectionConfig.RetiredKeyGrace"/>. The same key: nothing changes.
    /// <para>
    /// Fix round 1 (M3), accepted: only one previous key is kept. A second rotation within 24 h of the first overwrites it, so events still in
    /// flight that were signed with the first old key stop verifying before their 24 h are up.
    /// </para>
    /// </summary>
    internal async Task RotatePublicKeyAsync(PlatformDbContext db, Guid connectionId, string publicKey, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var connection = await db.Set<ProviderConnection>().AsNoTracking().SingleAsync(c => c.Id == connectionId, ct);
        var current = Config(connection)?.EventWebhookPublicKey;
        if (current == publicKey)
            return;
        var values = new Dictionary<string, string> { ["eventWebhookPublicKey"] = publicKey };
        if (!string.IsNullOrEmpty(current))
        {
            values["previousEventWebhookPublicKey"] = current;
            values["previousEventWebhookPublicKeyRetiredAt"] = time.GetUtcNow().UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        }
        await connections.SetConfigValuesAsync(db, connectionId, values, ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// A re-run of a Done <c>subdomain</c> that failed (the webhook update, <see cref="WebhookUpdateFailed"/>, with the old route key still active;
    /// fix round 1, M4: a record out of scope or a DNS write failure too): it stays Done, with <paramref name="code"/> as its LastError, so the
    /// operator sees it.
    /// </summary>
    private Task<ProvisioningResult.Problem> KeepDoneAsync(PlatformDbContext db, Guid tenantId, ProvisioningProblemKind kind, string code, string actor, CancellationToken ct) =>
        KeepDoneStepAsync(db, tenantId, OnboardingSteps.Subdomain, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain, kind, code, actor, ct);

    /// <summary>A failed re-run of a Done step: the step stays Done with <paramref name="code"/> as its LastError (final fix wave F1: never a demotion).</summary>
    private async Task<ProvisioningResult.Problem> KeepDoneStepAsync(
        PlatformDbContext db, Guid tenantId, string action, OnboardingTrack track, Guid? rooftopId, string step, ProvisioningProblemKind kind, string code,
        string actor, CancellationToken ct)
    {
        LogCallFailed(logger, tenantId, action, step, code);
        db.ChangeTracker.Clear();
        MessagingOnboarding? row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            row = await SetStepAsync(db, tenantId, track, rooftopId, step, OnboardingStepStatus.Done, null, code, actor, ct);
            await AuditAsync(db, row?.Id ?? rooftopId ?? tenantId, action, rooftopId, actor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
        }
        return new ProvisioningResult.Problem(kind, code, View: View(action, rooftopId, row));
    }

    // ---- test send ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>test-send</c> (subuser and subdomain Done): sets the rooftop's From address, then queues the fixed test email to <paramref name="to"/>
    /// through the normal path, <see cref="MessageService.QueueAsync"/> as <see cref="MessagePurpose.Transactional"/>: the recipient must be a
    /// customer of the tenant with that address (consent: an email is refused only after an opt-out) and the rooftop needs its crm inbound
    /// email address (the Reply-To). The group's <c>test-send</c> step goes WaitingOnProvider with ProviderRef the message id, in the same
    /// transaction; the sending gate lets exactly this message through before email is live, and the reconciler moves the step to Done once
    /// SendGrid reports it delivered.
    /// </summary>
    public async Task<ProvisioningResult> TestSendAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, string? to, string actor, CancellationToken ct)
    {
        const string action = OnboardingSteps.TestSend;
        var point = string.IsNullOrWhiteSpace(to) ? null : ContactPoints.NormalizeEmail(to);
        if (point is null)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "to");
        // Final review B9: the shared parent domain is needed only by a managed channel (a dealer-owned one never sends from it).
        var parent = SharedParentDomain();
        var ownDomainOnly = await DealerOwnedAsync(db, tenantId, ct);
        if (!ownDomainOnly && parent is null)
            return NotConfigured(DomainNotConfigured);
        if (!await RooftopExistsAsync(db, rooftopId, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        // Plan 5 Task 9: a dealer-owned channel tests from the rooftop's own domain only (it has no shared-domain sender), once connected. Read
        // again under the lock.
        ownDomainOnly = await DealerOwnedAsync(db, tenantId, ct);
        if (!ownDomainOnly && parent is null)
            return NotConfigured(DomainNotConfigured);
        if (ownDomainOnly && await NotConnectedAsync(db, ct) is { } notConnected)
            return notConnected;
        foreach (var step in new[] { OnboardingSteps.Subuser, OnboardingSteps.Subdomain })
            if (await StepRowAsync(db, OnboardingTrack.EmailGroup, null, step, ct) is not { Status: OnboardingStepStatus.Done })
                return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: step);
        if (await GroupConnectionAsync(db, ct) is not { } connection)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.Subuser);
        var customerId = await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.Address == point && !e.IsDeleted)
            .OrderBy(e => e.CreatedAt).ThenBy(e => e.Id).Select(e => (Guid?)e.CustomerId).FirstOrDefaultAsync(ct);
        if (customerId is null)
            return Conflict("test-send-no-customer");
        var rooftopName = await db.Set<Rooftop>().AsNoTracking().Where(r => r.Id == rooftopId).Select(r => r.Name).SingleAsync(ct);
        var addresses = await SenderAddressesAsync(db, tenantId, parent, [rooftopId], null, ownDomainOnly, ct);
        if (!addresses.ContainsKey(rooftopId))
            return Conflict(OwnDomainRequired);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await ApplySendersAsync(db, tenantId, connection.Id, addresses, ct);
        var queued = await messages.QueueAsync(db,
            new SendMessageInput(customerId.Value, rooftopId, ContactChannel.Email, point, null, TestSendBody(rooftopName), TestSendSubject(rooftopName),
                CountsAsResponse: false),
            MessagePurpose.Transactional, new HashSet<Guid> { rooftopId }, ct);
        switch (queued.Outcome)
        {
            case QueueOutcome.Queued:
                break;
            case QueueOutcome.Denied:
                return Conflict(queued.Reason ?? "denied");
            case QueueOutcome.NoSenderAddress:
                return Conflict("no-sender-address");
            default:
                return Conflict("test-send-refused");
        }
        var messageId = queued.MessageId!.Value;
        // Final fix wave (F1): the group's test-send is group-level, so a re-run on a Done step must never demote it (that would take email down
        // for every rooftop): the step stays Done and only follows the new test email (ProviderRef, LastError test-send-pending).
        // Patch after re-review (N3): only while email is live for the rooftop; otherwise back to WaitingOnProvider so the gate's onboarding
        // test exemption lets the new email through.
        var wasDone = await StepRowAsync(db, OnboardingTrack.EmailGroup, null, action, ct) is { Status: OnboardingStepStatus.Done }
                      && await new ChannelLiveStatus().IsLiveAsync(db, tenantId, rooftopId, ContactChannel.Email, ct);
        var row = await SetStepAsync(db, tenantId, OnboardingTrack.EmailGroup, null, action,
            wasDone ? OnboardingStepStatus.Done : OnboardingStepStatus.WaitingOnProvider, messageId.ToString("D"),
            wasDone ? OnboardingReconcilerJobHandler.TestSendPending : null, actor, ct);
        if (row is null)
            return Conflict("step-refused");
        await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
        await AuditAsync(db, row.Id, action, rooftopId, actor, "queued", ct);
        await tx.CommitAsync(ct);
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, row) with { MessageId = messageId });
    }

    // ---- own domain ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Fix round 1 (I1): an own domain needs the group's <c>subdomain</c> Done first: that step configures the signed event webhook, without which
    /// unsubscribes, spam reports and bounces never reach the CRM. 409 <c>onboarding-out-of-order</c> (blocking step <c>subdomain</c>,
    /// reason code <c>subdomain-required</c>) otherwise.
    /// </summary>
    private static async Task<ProvisioningResult.Problem?> SubdomainRequiredAsync(PlatformDbContext db, CancellationToken ct) =>
        await StepRowAsync(db, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain, ct) is { Status: OnboardingStepStatus.Done }
            ? null
            : new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "subdomain-required", BlockingStep: OnboardingSteps.Subdomain);

    private static OnboardingTrack DomainTrack(Guid? rooftopId) => rooftopId is null ? OnboardingTrack.EmailGroupDomain : OnboardingTrack.EmailRooftopDomain;

    /// <summary>
    /// <c>own-domain</c> (subuser Done; U-P4-3, spec 7.9 "dealer opt-in"): the dealer's own <paramref name="rawDomain"/> for the group (no rooftop,
    /// <c>EmailGroupDomain</c>) or one rooftop (<c>EmailRooftopDomain</c>), authenticated for the group's subuser (found or created). Refused: a
    /// malformed domain (400 <c>domain</c>) and the platform's own shared parent domain, its subdomains and parents (400
    /// <see cref="PlatformDomainRefused"/>). The <c>domain-requested</c> step is Done with ProviderRef the domain, and the response carries the
    /// CNAMEs for the dealer to publish in its DNS. Nothing is written to the platform zone. Once the unit's domain is verified, another domain
    /// is refused (409 <c>own-domain-already-verified</c>).
    /// </summary>
    public async Task<ProvisioningResult> OwnDomainAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string? rawDomain, string actor, CancellationToken ct)
    {
        const string action = "own-domain";
        if (NormalizeDomain(rawDomain) is not { } domain)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, "invalid", "domain");
        // Plan 5 Task 9: a dealer-owned channel authenticates the domain in the dealer's own account (its key; the parent key is not needed).
        var dealerOwned = await DealerOwnedAsync(db, tenantId, ct);
        var parentKey = ParentKey();
        if (!dealerOwned && parentKey is null)
            return NotConfigured(ParentNotConfigured);
        // Final review B9: a dealer-owned channel does not need the platform's shared parent domain (it is still refused as a dealer domain when set).
        var parent = SharedParentDomain();
        if (!dealerOwned && parent is null)
            return NotConfigured(DomainNotConfigured);
        if (parent is not null && IsPlatformDomain(domain, parent))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.Invalid, PlatformDomainRefused, "domain");
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
        var track = DomainTrack(rooftopId);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        if (dealerOwned && await NotConnectedAsync(db, ct) is { } notConnected)
            return notConnected;
        if (await StepRowAsync(db, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser, ct) is not { Status: OnboardingStepStatus.Done })
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.Subuser);
        var (account, accountProblem) = await AccountAsync(db, tenantId, dealerOwned, parentKey, ct);
        if (account is null)
            return accountProblem!;
        if (await SubdomainRequiredAsync(db, ct) is { } blocked)
            return blocked;
        var requested = await StepRowAsync(db, track, rooftopId, OnboardingSteps.DomainRequested, ct);
        if (await StepRowAsync(db, track, rooftopId, OnboardingSteps.DomainVerified, ct) is { Status: OnboardingStepStatus.Done })
        {
            if (requested?.ProviderRef != domain)
                return Conflict("own-domain-already-verified");
            // Fix round 1 (M5): the verified domain asked again: its records, read back (a look-up, never a create), and no step is touched.
            var current = await FindDomainAsync(account.Key, account.OnBehalfOf, domain, ct);
            if (current is not SendGridCallResult.Ok currentOk)
            {
                var (kind, _, code) = Classify(current);
                return new ProvisioningResult.Problem(kind, current is SendGridCallResult.NotFound ? "provider-object-missing" : code,
                    View: View(action, rooftopId, requested));
            }
            var live = await StepRowAsync(db, track, rooftopId, OnboardingSteps.Live, ct);
            return new ProvisioningResult.Ok(View(action, rooftopId, live ?? requested) with { DnsRecords = Records(currentOk.Body) });
        }

        if (await SetStepAsync(db, tenantId, track, rooftopId, OnboardingSteps.DomainRequested, OnboardingStepStatus.InProgress, domain, null, actor, ct) is null)
            return Conflict("step-refused");
        var authenticated = await EnsureDomainAsync(account.Key, account.OnBehalfOf, domain, ct);
        if (authenticated is not SendGridCallResult.Ok ok)
            return await FailAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.DomainRequested, authenticated, actor, ct);
        var records = Records(ok.Body);
        if (records is null || records.Any(x => x.Type != "cname" || !IsHostName(x.Data)
                                               || (x.Host != domain && !x.Host.EndsWith("." + domain, StringComparison.Ordinal))))
            return await FailCodeAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.DomainRequested, ProvisioningProblemKind.ProviderRejected,
                OnboardingStepStatus.ActionRequired, UnexpectedDnsRecord, actor, ct);
        var finished = await FinishAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.DomainRequested, OnboardingStepStatus.Done, domain, actor, ct);
        return finished is ProvisioningResult.Ok done ? new ProvisioningResult.Ok(done.View with { DnsRecords = records }) : finished;
    }

    /// <summary>Staff console Task 15: a unit's own domain as SendGrid has it now: its name and its records with SendGrid's per-record state.</summary>
    public sealed record OwnDomainRecords(Guid? RooftopId, string Domain, IReadOnlyList<DnsRecordView> DnsRecords);

    /// <summary>
    /// Staff console Task 15: <c>GET own-domain?rooftopId=</c>, read only. The unit's requested domain (<c>domain-requested</c> Done, its
    /// ProviderRef) looked up in the account that authenticated it (the group's subuser through the parent key, or a dealer-owned channel's own
    /// account with its own key), answered with its records and SendGrid's per-record <c>valid</c>. No lock, no step written, no provisioning audit
    /// row (reading a dealer-owned channel's key is audited as any key read is, by <see cref="ConnectionSecretReader"/>): a look-up never creates (a domain SendGrid no longer has is 422 <c>provider-object-missing</c>). Refused as the actions are: 503 platform
    /// settings (managed only), 404 store, 409 <see cref="SendGridAdoption.NotConnected"/> (dealer-owned), the account problems, 409
    /// <c>onboarding-out-of-order</c> at <c>domain-requested</c> while none is requested; SendGrid failures as reason codes (a refused dealer key:
    /// <see cref="SendGridAdoption.AuthFailedCode"/>). Logs carry reason codes only, never the domain or a record.
    /// </summary>
    public async Task<(OwnDomainRecords? Records, ProvisioningResult.Problem? Problem)> OwnDomainRecordsAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, CancellationToken ct)
    {
        var dealerOwned = await DealerOwnedAsync(db, tenantId, ct);
        var parentKey = ParentKey();
        if (!dealerOwned && parentKey is null)
            return (null, NotConfigured(ParentNotConfigured));
        if (!dealerOwned && SharedParentDomain() is null)
            return (null, NotConfigured(DomainNotConfigured));
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found"));
        if (dealerOwned && await NotConnectedAsync(db, ct) is { } notConnected)
            return (null, notConnected);
        var (account, accountProblem) = await AccountAsync(db, tenantId, dealerOwned, parentKey, ct);
        if (account is null)
            return (null, accountProblem);
        if (await StepRowAsync(db, DomainTrack(rooftopId), rooftopId, OnboardingSteps.DomainRequested, ct)
            is not { Status: OnboardingStepStatus.Done, ProviderRef: { Length: > 0 } domain })
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.DomainRequested));

        var found = await FindDomainAsync(account.Key, account.OnBehalfOf, domain, ct);
        if (found is SendGridCallResult.Ok ok && Records(ok.Body) is { } records)
            return (new OwnDomainRecords(rooftopId, domain, records), null);
        var (kind, _, code) = Classify(found is SendGridCallResult.Ok ? new SendGridCallResult.Unavailable() : found);
        if (found is SendGridCallResult.NotFound)
            code = "provider-object-missing";
        else if (dealerOwned && found is SendGridCallResult.AuthFailed)
            code = SendGridAdoption.AuthFailedCode;
        LogCallFailed(logger, tenantId, "own-domain-read", OnboardingSteps.DomainRequested, code);
        return (null, new ProvisioningResult.Problem(kind, code));
    }

    /// <summary>
    /// <c>own-domain/verify</c> (<c>domain-requested</c> Done): asks SendGrid to validate the unit's domain. Valid: in one transaction
    /// <c>domain-verified</c> and <c>live</c> Done and the From address of the rooftop (or of each of the group's rooftops without a live domain
    /// of its own) moved to <c>{rooftopSlug}@{domain}</c>; the Reply-To stays the rooftop's crm inbound address. Not valid yet: <c>domain-verified</c>
    /// ActionRequired <see cref="DomainNotVerified"/> (409); the dealer's DNS may still be propagating, so it may be run again.
    /// </summary>
    public async Task<ProvisioningResult> OwnDomainVerifyAsync(PlatformDbContext db, Guid tenantId, Guid? rooftopId, string actor, CancellationToken ct)
    {
        const string action = "own-domain-verify";
        var dealerOwned = await DealerOwnedAsync(db, tenantId, ct);
        var parentKey = ParentKey();
        if (!dealerOwned && parentKey is null)
            return NotConfigured(ParentNotConfigured);
        // Final review B9: only a managed channel needs the shared parent domain (its rooftops without a domain of their own send from it).
        var parent = SharedParentDomain();
        if (!dealerOwned && parent is null)
            return NotConfigured(DomainNotConfigured);
        if (rooftopId is { } r && !await RooftopExistsAsync(db, r, ct))
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotFound, "rooftop-not-found");
        var track = DomainTrack(rooftopId);

        await using var held = await LockAsync(db, tenantId, ct);
        if (held is null)
            return Busy();
        if (dealerOwned && await NotConnectedAsync(db, ct) is { } notConnected)
            return notConnected;
        var (account, accountProblem) = await AccountAsync(db, tenantId, dealerOwned, parentKey, ct);
        if (account is null)
            return accountProblem!;
        if (await SubdomainRequiredAsync(db, ct) is { } blocked)
            return blocked;
        if (await StepRowAsync(db, track, rooftopId, OnboardingSteps.DomainRequested, ct) is not { Status: OnboardingStepStatus.Done, ProviderRef: { Length: > 0 } domain })
            return new ProvisioningResult.Problem(ProvisioningProblemKind.OutOfOrder, "out-of-order", BlockingStep: OnboardingSteps.DomainRequested);

        // Final fix wave (F1): re-verifying a domain already verified (a live channel) never demotes it: a SendGrid blip, a DMARC look-up timeout
        // or any other failure is recorded as the step's LastError and the step stays Done (an operator who means to take it down sets it back
        // with the step endpoint).
        var wasDone = await StepRowAsync(db, track, rooftopId, OnboardingSteps.DomainVerified, ct) is { Status: OnboardingStepStatus.Done };
        Task<ProvisioningResult.Problem> FailCode(ProvisioningProblemKind kind, OnboardingStepStatus status, string code) => wasDone
            ? KeepDoneStepAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.DomainVerified, kind, code, actor, ct)
            : FailCodeAsync(db, tenantId, action, track, rooftopId, OnboardingSteps.DomainVerified, kind, status, code, actor, ct);
        Task<ProvisioningResult.Problem> Fail(SendGridCallResult result)
        {
            var (kind, status, code) = Classify(result);
            return FailCode(kind, status, code);
        }

        var found = await FindDomainAsync(account.Key, account.OnBehalfOf, domain, ct);
        if (found is SendGridCallResult.NotFound)
            return await FailCode(ProvisioningProblemKind.ProviderRejected, OnboardingStepStatus.ActionRequired, "provider-object-missing");
        if (found is not SendGridCallResult.Ok foundOk || SendGridProvisioningClient.Id(foundOk.Body, "id") is not { Length: > 0 } domainId)
            return await Fail(found is SendGridCallResult.Ok ? new SendGridCallResult.Unavailable() : found);
        var (validation, valid) = await ValidateAsync(account.Key, account.OnBehalfOf, domainId, ct);
        if (validation is not SendGridCallResult.Ok)
            return await Fail(validation);
        if (!valid)
            return await FailCode(ProvisioningProblemKind.Conflict, OnboardingStepStatus.ActionRequired, DomainNotVerified);
        // Fix round 1 (M1, spec 7.9): SPF/DKIM are SendGrid's (the CNAMEs above); DMARC is the dealer's own _dmarc TXT record.
        switch (await (services.GetService<IDmarcChecker>() ?? throw new InvalidOperationException("No IDmarcChecker is registered.")).CheckAsync(domain, ct))
        {
            case DmarcStatus.Missing:
                return await FailCode(ProvisioningProblemKind.Conflict, OnboardingStepStatus.ActionRequired, DmarcMissing);
            case DmarcStatus.Unavailable:
                return await FailCode(ProvisioningProblemKind.ProviderUnavailable, OnboardingStepStatus.InProgress, DmarcUnavailable);
        }

        var rooftops = rooftopId is { } one ? [one] : await RooftopsAsync(db, ct);
        var addresses = await SenderAddressesAsync(db, tenantId, parent, rooftops, (rooftopId, domain), dealerOwned, ct);
        MessagingOnboarding? live;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (await SetStepAsync(db, tenantId, track, rooftopId, OnboardingSteps.DomainVerified, OnboardingStepStatus.Done, domainId, null, actor, ct) is null)
                return Conflict("step-refused");
            live = await SetStepAsync(db, tenantId, track, rooftopId, OnboardingSteps.Live, OnboardingStepStatus.Done, null, null, actor, ct);
            if (live is null)
                return Conflict("step-refused");
            await ApplySendersAsync(db, tenantId, account.Connection.Id, addresses, ct);
            await AuditAsync(db, live.Id, action, rooftopId, actor, "live", ct);
            await tx.CommitAsync(ct);
        }
        LogProvisioned(logger, tenantId, action, rooftopId);
        return new ProvisioningResult.Ok(View(action, rooftopId, live));
    }

    [GeneratedRegex("^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)$", RegexOptions.CultureInvariant)]
    private static partial Regex DomainLabel();

    [GeneratedRegex("^(?:[a-z]{2,63}|xn--[a-z0-9-]{1,59})$", RegexOptions.CultureInvariant)]
    private static partial Regex TopLabel();

    [GeneratedRegex("^[a-z0-9_](?:[a-z0-9_-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex RecordLabel();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: connection {ConnectionId}'s staged webhook key {RouteId} could not be promoted (not staged within the grace).")]
    private static partial void LogPromoteFailed(ILogger logger, Guid tenantId, Guid connectionId, Guid routeId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: connection {ConnectionId}'s staged webhook key {RouteId} could not be promoted ({ExceptionType}); left pending for the reconciler.")]
    private static partial void LogPromotePending(ILogger logger, Guid tenantId, Guid connectionId, Guid routeId, string exceptionType);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: connection {ConnectionId}'s pending webhook key promotion finished: {Outcome}.")]
    private static partial void LogPendingPromotion(ILogger logger, Guid tenantId, Guid connectionId, string outcome);

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: email provisioning {Action} done for unit {RooftopId}.")]
    private static partial void LogProvisioned(ILogger logger, Guid tenantId, string action, Guid? rooftopId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: email provisioning {Action} ({Step}) did not complete: {Reason}.")]
    private static partial void LogCallFailed(ILogger logger, Guid tenantId, string action, string step, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: onboarding step {Track}/{Step} could not be set {Status} ({Result}).")]
    private static partial void LogStepRefused(ILogger logger, Guid tenantId, OnboardingTrack track, string step, OnboardingStepStatus status, string result);
}
