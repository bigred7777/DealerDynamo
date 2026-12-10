using System.Globalization;
using System.Text.Json;
using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Crm.Messaging.Twilio;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.SendGrid;

/// <summary>
/// Plan 5 Task 9: bring-your-own SendGrid. A dealer-owned email channel (<c>email.dealerOwnedAccount</c>) works inside the dealer's own
/// SendGrid account with the dealer's own key (Task 7: verified, <c>verifiedAccountRef</c> = the account's <c>user_id</c>), and <b>never</b> with
/// the platform's parent key or an <c>on-behalf-of</c> header. Nothing is created there but the signed event webhook (here) and the dealer's
/// own domain authentication (<see cref="SendGridProvisioning.OwnDomainAsync"/>): no subuser, no API key, no shared-domain sender.
/// <para>
/// <b><see cref="ConnectAsync"/></b> uses SendGrid's multiple Event Webhooks API (<see cref="AllPath"/>: <c>max_allowed</c> and the account's
/// webhooks). Our webhook is the one whose id the connection recorded (<c>eventWebhookId</c>) or whose URL is our active route key's. Without
/// one: while the account has fewer webhooks than its plan allows, ours is <b>added</b> beside the dealer's (theirs untouched); on a plan full
/// with a single webhook (the single-webhook case) that webhook is replaced, but only with <c>replaceWebhook</c> when it sends to another host
/// (<see cref="WebhooksWouldBeReplaced"/>, naming host names only); a plan full of several webhooks is refused
/// (<see cref="WebhookLimitReached"/>): the dealer removes one, we never choose which. Writes, in order, each read back when its outcome is
/// unclear: a new webhook is created disabled on a staged route key and its id recorded at once (so a retry reuses it); signing is enabled and
/// SendGrid's verification key checked (<see cref="SendGridProvisioning.IsP256PublicKey"/>) and stored (rotated, the previous kept 24 h); the
/// webhook is enabled with our URL and events; the staged key is promoted once SendGrid has it. Then one transaction records the webhook id and
/// marks <c>EmailGroup</c> <c>subuser</c> and <c>subdomain</c> Done, adopted (<see cref="OnboardingService.AdoptedEmailSteps"/>), schedules the
/// reconciler (which reports drift, <see cref="WebhooksChanged"/>, and never repairs) and writes the <c>Ops:ProvisionEmail</c> row. When
/// SendGrid already has everything (a repeat, or a retry after our transaction failed) nothing is written there; only a missing record is.
/// </para>
/// <para>
/// Holds the tenant's email provisioning lock (<see cref="SendGridProvisioning.LockResource"/>) and opens only short transactions, never across
/// a provider call. Logs, audit rows and problems carry ids and reason codes only: never a key, an address or a webhook URL.
/// </para>
/// Stateless (a singleton).
/// </summary>
public sealed partial class SendGridAdoption(
    SendGridProvisioningClient client, SendGridProvisioning provisioning, ProviderConnectionService connections, ProviderWebhookRouteService routes,
    ConnectionSecretReader secrets, OnboardingService onboarding, IConfiguration configuration, TimeProvider time, ILogger<SendGridAdoption> logger)
{
    public const string NotDealerOwned = TwilioAdoption.NotDealerOwned;
    public const string ConnectionMissing = TwilioAdoption.ConnectionMissing;
    public const string KeysNotVerified = TwilioAdoption.KeysNotVerified;
    public const string WebhooksWouldBeReplaced = TwilioAdoption.WebhooksWouldBeReplaced;
    public const string WebhooksChanged = TwilioAdoption.WebhooksChanged;
    public const string WebhookLimitReached = "webhook-limit-reached";

    /// <summary>Fix round 1: SendGrid refused (403) adding our event webhook beside the dealer's: the key may not create webhooks.</summary>
    public const string WebhookCreateForbidden = "sendgrid-webhook-create-forbidden";

    /// <summary>Review fix round 1: a dealer-owned email step that needs the dealer's account connected first (<see cref="ConnectedAsync"/>).</summary>
    public const string NotConnected = "sendgrid-not-connected";

    /// <summary>Review fix round 1: the reconciler's read was refused with 403 (the step stays as it is; cleared when a later check passes).</summary>
    public const string ForbiddenCode = "sendgrid-forbidden";

    /// <summary>Fix round 1: the connection is in SendGrid's EU region, whose API the platform's provisioning calls do not use.</summary>
    public const string RegionNotSupported = "sendgrid-region-not-supported";
    public const string AuthFailedCode = ProviderKeyVerifier.SendGridAuthFailed;

    /// <summary>The connection config member recording our event webhook's id in the dealer's account.</summary>
    public const string WebhookIdMember = "eventWebhookId";

    public const string AllPath = "/v3/user/webhooks/event/settings/all";

    /// <summary>The friendly name our webhook carries in the dealer's SendGrid account.</summary>
    public const string FriendlyName = "DealerDynamo CRM";

    public static string WebhookPath(string id) => SendGridProvisioning.EventSettingsPath + "/" + Uri.EscapeDataString(id);

    public static string SignedPath(string id) => SendGridProvisioning.SignedSettingsPath + "/" + Uri.EscapeDataString(id);

    /// <summary>Test seam: awaited inside the record transaction, before it commits (a throw rolls the record back).</summary>
    internal Func<Task>? BeforeRecord { get; set; }

    /// <summary>Test seam: awaited between SendGrid's confirmation and the route key promotion, with the staged key's row id (a throw fails the promotion).</summary>
    internal Func<Guid, Task>? BeforePromote { get; set; }

    /// <summary>Whether the dealer's account is connected: the group's <c>subuser</c> and <c>subdomain</c> Done and carrying the adopted marker.</summary>
    public static async Task<bool> ConnectedAsync(PlatformDbContext db, CancellationToken ct)
    {
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null && o.Status == OnboardingStepStatus.Done
                        && (o.Step == OnboardingSteps.Subuser || o.Step == OnboardingSteps.Subdomain))
            .Select(o => new { o.Step, o.ConfigJson }).ToListAsync(ct);
        return OnboardingService.AdoptedEmailSteps.All(step => rows.Any(o => o.Step == step && OnboardingService.IsAdopted(o.ConfigJson)));
    }

    // ---- shared with the provisioning actions and the reconciler ---------------------------------------------------------------------------

    /// <summary>A dealer's own SendGrid account: its connection, parsed config, verified account reference (<c>user_id</c>) and key.</summary>
    public sealed record DealerAccount(ProviderConnection Connection, SendGridConnectionConfig Config, string AccountRef, string Key)
    {
        private bool PrintMembers(System.Text.StringBuilder builder)
        {
            builder.Append("ConnectionId = ").Append(Connection.Id).Append(", AccountRef = ").Append(AccountRef);
            return true;
        }
    }

    /// <summary>The connection's <c>verifiedAccountRef</c> (the SendGrid <c>user_id</c> its key was verified for) when it is dealer-owned and has one.</summary>
    public static string? VerifiedAccountRef(ProviderConnection connection) =>
        connection.Ownership == ConnectionOwnership.Dealer
        && SendGridProvisioningClient.Text(Parse(connection.ConfigJson), ProviderConnectionService.VerifiedAccountRefKey) is { Length: > 0 and <= ProviderKeyVerifier.MaxAccountRefLength } r
        && r.All(char.IsAsciiDigit)
            ? r
            : null;

    /// <summary>A string member of the connection's config, or null.</summary>
    public static string? ConfigValue(ProviderConnection connection, string name) => SendGridProvisioningClient.Text(Parse(connection.ConfigJson), name);

    /// <summary>
    /// The group's dealer-owned SendGrid account and its key, or the problem: 409 <see cref="ConnectionMissing"/> (no dealer-owned connection),
    /// <see cref="KeysNotVerified"/> (no verified key), <see cref="SendGridProvisioning.ConnectionConfigInvalid"/>; 403
    /// <c>secret-access-denied</c> while an operator impersonates.
    /// </summary>
    public static async Task<(DealerAccount? Account, ProvisioningResult.Problem? Problem)> DealerAccountAsync(
        PlatformDbContext db, Guid tenantId, ConnectionSecretReader secrets, CancellationToken ct)
    {
        if (await SendGridProvisioning.GroupConnectionAsync(db, ct) is not { Ownership: ConnectionOwnership.Dealer } connection)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, ConnectionMissing));
        if (connection.SecretVersion < 1 || VerifiedAccountRef(connection) is not { } accountRef)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, KeysNotVerified));
        if (SendGridProvisioning.Config(connection) is not { } config)
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, SendGridProvisioning.ConnectionConfigInvalid));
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
        return string.IsNullOrEmpty(credentials.SendGridApiKey)
            ? (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, KeysNotVerified))
            : (new DealerAccount(connection, config, accountRef, credentials.SendGridApiKey), null);
    }

    /// <summary>
    /// Whether <paramref name="webhook"/> (a webhook object of SendGrid's) is ours as it should be: enabled, on <paramref name="url"/>, with every
    /// event the CRM needs (<see cref="SendGridProvisioning.WebhookEvents"/> set true) turned on.
    /// </summary>
    public static bool IsInPlace(JsonElement webhook, string url) =>
        SendGridProvisioningClient.Flag(webhook, "enabled") && SendGridProvisioningClient.Text(webhook, "url") == url
        && SendGridProvisioning.WebhookEvents.Where(e => e.Value).All(e => SendGridProvisioningClient.Flag(webhook, e.Key));

    // ---- connect ------------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Connects the group's dealer-owned SendGrid account (see the class summary). Refused, with nothing changed anywhere: 409
    /// <see cref="NotDealerOwned"/>, <see cref="ConnectionMissing"/>, <see cref="KeysNotVerified"/>, <see cref="TwilioAdoption.ModeSwitchNotSupported"/>
    /// (final review B3: the subuser step Done but not adopted, or adopted for another account; before any provider call),
    /// <see cref="WebhooksWouldBeReplaced"/> (with <c>detail</c> naming hosts only; final review B4: also for a webhook on our host that is not
    /// this connection's), <see cref="WebhookLimitReached"/>; 503 <c>webhooks-not-configured</c>. A failed write marks nothing
    /// Done and promotes nothing.
    /// </summary>
    public async Task<ProvisioningResult> ConnectAsync(PlatformDbContext db, Guid tenantId, bool replaceWebhook, string actor, CancellationToken ct)
    {
        const string action = "adopt";
        // Review fix round 1: the one shared rule (a dealer-owned email connection; with none yet, the entitlement).
        if (!await ProviderConnectionService.IsDealerOwnedAsync(db, tenantId, ProviderChannel.Email, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct))
            return Refused(tenantId, action, NotDealerOwned);
        if (MessagingProviders.NormalizePublicBaseUrl(configuration[MessagingProviders.WebhooksPublicBaseUrlKey]) is not { } baseUrl)
            return new ProvisioningResult.Problem(ProvisioningProblemKind.NotConfigured, SendGridProvisioning.WebhooksNotConfigured);

        await using var held = await SendGridProvisioning.LockAsync(db, tenantId, ct);
        if (held is null)
            return SendGridProvisioning.Busy();
        var (account, problem) = await DealerAccountAsync(db, tenantId, secrets, ct);
        if (account is null)
            return problem!;
        var key = account.Key;
        var connectionId = account.Connection.Id;
        // Fix round 1: an EU-region account is never called on the global API with its key.
        if (account.Config.Region != SendGridRegion.Global)
            return Refused(tenantId, action, RegionNotSupported);
        // Final review B3 (ruling R15): managed-era progress (a subuser step Done that was not adopted), or one adopted from another SendGrid
        // account, would count as this account's (live at once, senders on a domain this account never authenticated). Refused before any
        // provider call; a switch needs engineering.
        var groupSteps = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null).ToListAsync(ct);
        if (groupSteps.FirstOrDefault(o => o.Step == OnboardingSteps.Subuser) is { Status: OnboardingStepStatus.Done } subuser
            && (!OnboardingService.IsAdopted(subuser.ConfigJson) || subuser.ProviderRef != account.AccountRef))
            return Refused(tenantId, action, TwilioAdoption.ModeSwitchNotSupported);

        // Read, and decide, before anything is written.
        var all = await client.GetAsync(key, null, AllPath, ct);
        if (all is not SendGridCallResult.Ok allOk)
            return await CallFailedAsync(db, tenantId, action, connectionId, all, null, ct);
        if (allOk.Body.ValueKind != JsonValueKind.Object || !allOk.Body.TryGetProperty("webhooks", out var list) || list.ValueKind != JsonValueKind.Array)
            return await CallFailedAsync(db, tenantId, action, connectionId, new SendGridCallResult.Unavailable(), null, ct);
        var webhooks = list.EnumerateArray().Where(w => SendGridProvisioningClient.Id(w, "id") is { Length: > 0 }).Select(w => w.Clone()).ToList();
        var maxAllowed = allOk.Body.TryGetProperty("max_allowed", out var max) && max.TryGetInt32(out var m) && m > 0 ? m : 1;

        var activeKey = await routes.GetActiveKeyAsync(tenantId, connectionId, ct);
        var activeUrl = activeKey is null ? null : baseUrl + SendGridEmailProvider.EventsPath(activeKey);
        var recordedId = ConfigValue(account.Connection, WebhookIdMember);
        JsonElement? target = webhooks.Where(w => SendGridProvisioningClient.Id(w, "id") == recordedId).Select(w => (JsonElement?)w).FirstOrDefault()
                              ?? webhooks.Where(w => activeUrl is not null && SendGridProvisioningClient.Text(w, "url") == activeUrl).Select(w => (JsonElement?)w).FirstOrDefault();
        if (target is null && webhooks.Count >= maxAllowed)
        {
            var hosts = webhooks.Select(w => HostOf(SendGridProvisioningClient.Text(w, "url"))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (webhooks.Count > 1)
                return Refused(tenantId, action, WebhookLimitReached,
                    $"The SendGrid account already has the {webhooks.Count.ToString(CultureInfo.InvariantCulture)} event webhooks its plan allows"
                    + (hosts.Count > 0 ? ", sending to " + string.Join(", ", hosts) : "") + ". Remove one in SendGrid, then connect again.",
                    HostViews(hosts, baseUrl));
            if (hosts.Count > 0 && !replaceWebhook)
                return Refused(tenantId, action, WebhooksWouldBeReplaced,
                    "The SendGrid account's event webhook already sends to " + string.Join(", ", hosts)
                    + ". Its plan allows one webhook, so connecting replaces it; send replaceWebhook: true to go ahead.", HostViews(hosts, baseUrl));
            target = webhooks[0];
        }

        // Final review B4: our own host, but not this connection's route key: another DealerDynamo connection's webhook (another tenant holding a
        // key to this account). Taking it over needs consent; the problem names the host only.
        if (target is { } chosen && !replaceWebhook
            && await TwilioAdoption.AnotherConnectionsHostAsync(db, SendGridProvisioningClient.Text(chosen, "url"), baseUrl, activeKey, connectionId,
                "sendgrid", ProviderWebhookRouteService.RetiredGrace(configuration), ct) is { } otherHost)
            return Refused(tenantId, action, WebhooksWouldBeReplaced,
                "The SendGrid account's event webhook already sends to " + otherHost + ". Connecting replaces it; send replaceWebhook: true to go ahead.",
                [new WebhookHostView(otherHost, true)]);

        var targetId = target is { } t ? SendGridProvisioningClient.Id(t, "id") : null;
        string? publicKey = null;
        var inPlace = false;
        if (target is { } current && activeUrl is not null && IsInPlace(current, activeUrl))
        {
            var signed = await client.GetAsync(key, null, SignedPath(targetId!), ct);
            if (signed is not (SendGridCallResult.Ok or SendGridCallResult.NotFound))
                return await CallFailedAsync(db, tenantId, action, connectionId, signed, null, ct);
            publicKey = signed is SendGridCallResult.Ok signedOk ? SendGridProvisioningClient.Text(signedOk.Body, "public_key")?.Trim() : null;
            inPlace = SendGridProvisioning.IsP256PublicKey(publicKey);
        }

        if (inPlace)
        {
            var steps = await db.Set<MessagingOnboarding>().AsNoTracking().Where(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null).ToListAsync(ct);
            var recordCurrent = recordedId == targetId && SendGridProvisioning.Config(account.Connection)?.EventWebhookPublicKey == publicKey
                                && OnboardingService.AdoptedEmailSteps.All(step => steps.Any(o => o.Step == step && o.Status == OnboardingStepStatus.Done
                                                                                                   && OnboardingService.IsAdopted(o.ConfigJson) && o.LastError is null));
            if (recordCurrent)
                return new ProvisioningResult.Ok(SendGridProvisioning.View(action, null, steps.Single(o => o.Step == OnboardingSteps.Subdomain)) with { ConnectionId = connectionId });
            // SendGrid has it all; only our record is behind (a retry after our transaction failed): the key is stored, nothing written there.
            await provisioning.RotatePublicKeyAsync(db, connectionId, publicKey!, ct);
        }
        else
        {
            var (writtenId, failed) = await WriteWebhookAsync(db, tenantId, account, targetId, baseUrl, actor, ct);
            if (failed is not null)
                return failed;
            targetId = writtenId;
        }

        return await RecordAsync(db, tenantId, account, targetId!, actor, ct);
    }

    /// <summary>
    /// The writes: a new webhook (when <paramref name="targetId"/> is null) created disabled on a staged route key, its id recorded at once;
    /// signing enabled and the key stored; the webhook enabled with our URL and events; the staged key promoted. Returns the webhook id, or the
    /// problem (nothing promoted, nothing Done).
    /// </summary>
    private async Task<(string? Id, ProvisioningResult.Problem? Problem)> WriteWebhookAsync(
        PlatformDbContext db, Guid tenantId, DealerAccount account, string? targetId, string baseUrl, string actor, CancellationToken ct)
    {
        const string action = "adopt";
        var key = account.Key;
        var connectionId = account.Connection.Id;
        (Guid Id, string Key) staged;
        db.ChangeTracker.Clear();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            staged = await routes.StageAsync(db, tenantId, connectionId, ProviderKind.SendGrid, ct);
            await tx.CommitAsync(ct);
        }
        var url = baseUrl + SendGridEmailProvider.EventsPath(staged.Key);
        var settings = new Dictionary<string, object> { ["enabled"] = true, ["url"] = url };
        foreach (var (name, on) in SendGridProvisioning.WebhookEvents)
            settings[name] = on;

        if (targetId is null)
        {
            // Added disabled: no event is sent before signing is on and its key is stored.
            var create = new Dictionary<string, object>(settings) { ["enabled"] = false, ["friendly_name"] = FriendlyName };
            var created = await client.PostAsync(key, null, SendGridProvisioning.EventSettingsPath, create, ct);
            // Fix round 1: no published API-key scope governs adding a webhook, so it is not checked up front: a 403 says so, distinctly.
            if (created is SendGridCallResult.AuthFailed { Status: 403 })
                return (null, await FailedCodeAsync(db, tenantId, action, connectionId, ProvisioningProblemKind.ProviderRejected, WebhookCreateForbidden, actor, ct));
            targetId = created is SendGridCallResult.Ok createdOk ? SendGridProvisioningClient.Id(createdOk.Body, "id") : null;
            if (targetId is null && created is SendGridCallResult.Ok or SendGridCallResult.Unknown)
            {
                // Maybe created: the account's list decides (the staged URL is unique to this attempt).
                if (await client.GetAsync(key, null, AllPath, ct) is SendGridCallResult.Ok again && again.Body.TryGetProperty("webhooks", out var items)
                    && items.ValueKind == JsonValueKind.Array)
                    targetId = items.EnumerateArray().Where(w => SendGridProvisioningClient.Text(w, "url") == url)
                        .Select(w => SendGridProvisioningClient.Id(w, "id")).FirstOrDefault(id => id is { Length: > 0 });
                if (targetId is null)
                    return (null, await CallFailedAsync(db, tenantId, action, connectionId, new SendGridCallResult.Unknown(), actor, ct));
            }
            if (targetId is null)
                return (null, await CallFailedAsync(db, tenantId, action, connectionId, created, actor, ct));
        }
        if (targetId.Length > MessagingOnboarding.MaxProviderRefLength || targetId.Any(char.IsControl))
            return (null, await CallFailedAsync(db, tenantId, action, connectionId, new SendGridCallResult.Unknown(), actor, ct));
        // Recorded before anything else, so a retry after any later failure finds this webhook by its id (never adds a second).
        if (ConfigValue(account.Connection, WebhookIdMember) != targetId)
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await connections.SetConfigValuesAsync(db, connectionId, new Dictionary<string, string> { [WebhookIdMember] = targetId }, ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }

        // Signing first, so its key is stored before any event can reach the new URL.
        var signed = await client.PatchAsync(key, null, SignedPath(targetId), new { enabled = true }, ct);
        if (signed is SendGridCallResult.Unknown)
            signed = await client.GetAsync(key, null, SignedPath(targetId), ct);
        if (signed is not SendGridCallResult.Ok signedOk)
            return (null, await CallFailedAsync(db, tenantId, action, connectionId, signed, actor, ct));
        var publicKey = SendGridProvisioningClient.Text(signedOk.Body, "public_key")?.Trim();
        if (!SendGridProvisioning.IsP256PublicKey(publicKey))
            return (null, await FailedCodeAsync(db, tenantId, action, connectionId, ProvisioningProblemKind.ProviderUnknown, SendGridProvisioning.BadPublicKey, actor, ct));
        await provisioning.RotatePublicKeyAsync(db, connectionId, publicKey!, ct);

        var updated = await client.PatchAsync(key, null, WebhookPath(targetId), settings, ct);
        if (updated is SendGridCallResult.Unknown)
        {
            // Maybe applied: a read decides.
            var read = await client.GetAsync(key, null, WebhookPath(targetId), ct);
            if (read is SendGridCallResult.Ok readOk && IsInPlace(readOk.Body, url))
                updated = read;
        }
        if (updated is not SendGridCallResult.Ok)
            return (null, await CallFailedAsync(db, tenantId, action, connectionId, updated, actor, ct));

        try
        {
            if (BeforePromote is { } promoteHook)
                await promoteHook(staged.Id);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await routes.PromoteAsync(db, tenantId, connectionId, ProviderKind.SendGrid, staged.Id, ct, ProviderWebhookRouteService.RetiredGrace(configuration));
            await tx.CommitAsync(ct);
            return (targetId, null);
        }
        catch (SqlException e) when (e.Number == 50044)
        {
            // The staged key aged past the grace: nothing promoted; the next connect stages a new one.
            db.ChangeTracker.Clear();
            return (null, await FailedCodeAsync(db, tenantId, action, connectionId, ProvisioningProblemKind.Conflict, SendGridProvisioning.WebhookPromoteFailed, actor, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // SendGrid has the staged key's URL (it routes for the grace): recorded on the subdomain step for the reconciler (or the next connect)
            // to promote. The step is not made Done here (a Done step stays Done).
            db.ChangeTracker.Clear();
            LogRefused(logger, tenantId, action, WebhookPromotion.PendingCode + ":" + e.GetType().Name);
            var wasDone = await db.Set<MessagingOnboarding>().AsNoTracking().AnyAsync(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null
                && o.Step == OnboardingSteps.Subdomain && o.Status == OnboardingStepStatus.Done, ct);
            var row = await WebhookPromotion.RecordPendingAsync(db, onboarding, tenantId, OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain,
                wasDone ? OnboardingStepStatus.Done : OnboardingStepStatus.ActionRequired, null, staged, time.GetUtcNow().UtcDateTime, actor,
                rowId => SendGridProvisioning.AuditAsync(db, rowId, action, null, actor, "failed:" + WebhookPromotion.PendingCode, ct), ct);
            return (null, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, WebhookPromotion.PendingCode,
                View: row is null ? null : SendGridProvisioning.View(action, null, row) with { ConnectionId = connectionId }));
        }
    }

    /// <summary>
    /// One transaction: the webhook id in the connection's config, <c>EmailGroup</c> <c>subuser</c> (ProviderRef the account's <c>user_id</c>)
    /// and <c>subdomain</c> (ProviderRef the webhook id) Done and adopted, the reconciler scheduled, the audit row.
    /// </summary>
    private async Task<ProvisioningResult> RecordAsync(PlatformDbContext db, Guid tenantId, DealerAccount account, string webhookId, string actor, CancellationToken ct)
    {
        const string action = "adopt";
        db.ChangeTracker.Clear();
        Guid rowId;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await connections.SetConfigValuesAsync(db, account.Connection.Id, new Dictionary<string, string> { [WebhookIdMember] = webhookId }, ct);
            var refs = new Dictionary<string, string?> { [OnboardingSteps.Subuser] = account.AccountRef, [OnboardingSteps.Subdomain] = webhookId };
            if (await onboarding.MarkAdoptedAsync(db, tenantId, OnboardingTrack.EmailGroup, null, OnboardingService.AdoptedEmailSteps, refs, actor, ct)
                is not OnboardingWriteResult.Ok marked)
                return Refused(tenantId, action, "step-refused");
            rowId = marked.RowId;
            await OnboardingReconcilerJobHandler.ScheduleAsync(db, tenantId, time.GetUtcNow().UtcDateTime, ct);
            await SendGridProvisioning.AuditAsync(db, rowId, action, null, actor, "adopted", ct);
            if (BeforeRecord is { } hook)
                await hook();
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        LogConnected(logger, tenantId, account.Connection.Id);
        var row = await db.Set<MessagingOnboarding>().AsNoTracking().SingleAsync(o => o.Id == rowId, ct);
        return new ProvisioningResult.Ok(SendGridProvisioning.View(action, null, row) with { ConnectionId = account.Connection.Id });
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// A failed SendGrid call as a problem (reason codes only): 401/403 → 502 <see cref="AuthFailedCode"/>; on 401 (an unknown or revoked key,
    /// fix round 1) the connection is also marked AuthFailed, as Twilio's adoption does, so sends stop with that reason; a 403 (it can mean a
    /// missing scope) leaves the connection as it is; another 4xx → 422 <c>sendgrid-http-{status}</c>; 404 → 422 <c>sendgrid-not-found</c>; unclear → 502
    /// <c>provider-outcome-unknown</c>; unavailable → 503. With <paramref name="auditActor"/> (a failed write) the <c>Ops:ProvisionEmail</c> row
    /// records the outcome.
    /// </summary>
    private async Task<ProvisioningResult.Problem> CallFailedAsync(
        PlatformDbContext db, Guid tenantId, string action, Guid connectionId, SendGridCallResult result, string? auditActor, CancellationToken ct)
    {
        var (kind, code) = result switch
        {
            SendGridCallResult.AuthFailed => (ProvisioningProblemKind.ProviderAuthFailed, AuthFailedCode),
            SendGridCallResult.Rejected rejected => (ProvisioningProblemKind.ProviderRejected, SendGridProvisioningClient.ReasonCode(rejected)),
            SendGridCallResult.NotFound => (ProvisioningProblemKind.ProviderRejected, "sendgrid-not-found"),
            SendGridCallResult.Unknown => (ProvisioningProblemKind.ProviderUnknown, SendGridProvisioning.OutcomeUnknown),
            _ => (ProvisioningProblemKind.ProviderUnavailable, SendGridProvisioning.ProviderUnavailableCode),
        };
        if (result is SendGridCallResult.AuthFailed { Status: 401 })
        {
            db.ChangeTracker.Clear();
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                await connections.MarkAuthFailedAsync(db, connectionId, AuthFailedCode, ct);
                await tx.CommitAsync(ct);
            }
            db.ChangeTracker.Clear();
        }
        return auditActor is null
            ? Logged(tenantId, action, new ProvisioningResult.Problem(kind, code))
            : await FailedCodeAsync(db, tenantId, action, connectionId, kind, code, auditActor, ct);
    }

    private async Task<ProvisioningResult.Problem> FailedCodeAsync(
        PlatformDbContext db, Guid tenantId, string action, Guid connectionId, ProvisioningProblemKind kind, string code, string actor, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // Review fix round 1: the row names the connection, so its entity type is the connection's.
            await SendGridProvisioning.AuditAsync(db, nameof(ProviderConnection), connectionId, action, null, actor, "failed:" + code, ct);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        return Logged(tenantId, action, new ProvisioningResult.Problem(kind, code));
    }

    private ProvisioningResult.Problem Logged(Guid tenantId, string action, ProvisioningResult.Problem problem)
    {
        LogRefused(logger, tenantId, action, problem.ReasonCode);
        return problem;
    }

    private ProvisioningResult.Problem Refused(
        Guid tenantId, string action, string code, string? detail = null, IReadOnlyList<WebhookHostView>? hosts = null) =>
        Logged(tenantId, action, new ProvisioningResult.Problem(ProvisioningProblemKind.Conflict, code, Detail: detail, WebhookHosts: hosts));

    /// <summary>
    /// Staff console Task 15: the refusal's hosts, each marked when it is DealerDynamo's own webhook host (<paramref name="baseUrl"/>'s), for the
    /// problem's <c>webhookHosts</c> extension. Host names only.
    /// </summary>
    private static List<WebhookHostView> HostViews(IEnumerable<string> hosts, string baseUrl)
    {
        var ours = HostOf(baseUrl);
        return hosts.Select(h => new WebhookHostView(h, string.Equals(h, ours, StringComparison.OrdinalIgnoreCase))).ToList();
    }

    /// <summary>A webhook URL's host name only (null when empty; <c>(not a URL)</c> when unparseable): never the URL, which can carry a token.</summary>
    private static string? HostOf(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host) ? uri.IdnHost : "(not a URL)";
    }

    private static JsonElement Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return default;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Tenant {TenantId}: the dealer's own SendGrid account was connected (connection {ConnectionId}).")]
    private static partial void LogConnected(ILogger logger, Guid tenantId, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Tenant {TenantId}: SendGrid adoption {Action} did not complete: {Reason}.")]
    private static partial void LogRefused(ILogger logger, Guid tenantId, string action, string reason);
}
