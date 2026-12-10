using System.Text.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>The outcome of a <see cref="ProviderConnectionService"/> write. Messages never contain a credential.</summary>
public abstract record ConnectionWriteResult
{
    private ConnectionWriteResult() { }

    /// <summary>Saved. <see cref="RowVersion"/> is the connection's new version (the ETag).</summary>
    public sealed record Ok(Guid ConnectionId, byte[] RowVersion, int SecretVersion, string? SecretHint) : ConnectionWriteResult
    {
        /// <summary>
        /// Plan 4 Task 9: the webhook route key issued when the connection was created (its only appearance in clear: only its hash and its
        /// ciphertext are stored); null for every other write.
        /// </summary>
        public string? WebhookRouteKey { get; init; }
    }

    /// <summary>A request field is not valid (<see cref="Field"/> is the JSON path, e.g. <c>credentials.twilioAuthToken</c>).</summary>
    public sealed record Invalid(string Field, string Message) : ConnectionWriteResult;

    /// <summary>No such connection in the context's tenant.</summary>
    public sealed record NotFound : ConnectionWriteResult;

    /// <summary>No such rooftop in the context's tenant.</summary>
    public sealed record RooftopNotFound : ConnectionWriteResult;

    /// <summary>The expected row version does not match (412).</summary>
    public sealed record PreconditionFailed : ConnectionWriteResult;

    /// <summary>
    /// Refused by the connection's state (409): another connection is already active for the same tenant-or-rooftop and channel, or (Plan 5
    /// Task 7) a reason code: <see cref="ProviderConnectionService.AccountModeMismatch"/>, <see cref="ProviderConnectionService.AccountChanged"/>,
    /// <see cref="ProviderConnectionService.NotDealerOwned"/>, <see cref="ProviderConnectionService.DealerOwnedNeedsVerification"/>.
    /// </summary>
    public sealed record Conflict(string Message) : ConnectionWriteResult;
}

/// <summary>
/// Provider connections (Plan 4 Task 5, spec 7.3): creating one, setting its status, and the only write path for its secret,
/// <see cref="PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, CancellationToken)"/>. Stateless; every method works
/// on the caller's context (and joins its transaction, or opens one), so the ops endpoints can add their <c>Ops:</c> audit row atomically.
/// <para>
/// Secrets: the credential JSON is encrypted with <see cref="IFieldEncryptor"/> (purpose <see cref="Purposes.ProviderConnectionCredentials"/>),
/// bound to a secret row id generated here before encrypting, and stored through <c>integration.usp_PutProviderConnectionSecret</c> (the table
/// is ProcOnly), which inserts the new version and retires the previous one. The connection row then records only the version, the hint (last 4
/// of the primary secret, or <c>****</c>), when and by whom; those changes are what the audit trail shows. Nothing here logs, audits or
/// returns a credential.
/// </para>
/// </summary>
public sealed class ProviderConnectionService(IFieldEncryptor encryptor, TimeProvider time, ProviderWebhookRouteService routes, ProviderKeyVerifier verifier)
{
    /// <summary>Plan 5 Task 7: the connection's ownership does not match the channel's mode (its dealer-owned entitlement), or the other mode's connection is in use (409).</summary>
    public const string AccountModeMismatch = "account-mode-mismatch";

    /// <summary>Plan 5 Task 7: verified keys belong to another account than the one the connection's current secret was verified for (409).</summary>
    public const string AccountChanged = "account-changed";

    /// <summary>Plan 5 Task 7: <see cref="PutDealerSecretAsync(PlatformDbContext, Guid, ProviderCredentials, string, CancellationToken)"/> on a platform-owned connection (409).</summary>
    public const string NotDealerOwned = "not-dealer-owned";

    /// <summary>
    /// Fix round 1 (review M2): <see cref="PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, byte[], CancellationToken)"/>
    /// on a dealer-owned connection (409): its keys are stored only once verified, through <see cref="PutDealerSecretAsync(PlatformDbContext, Guid, ProviderCredentials, string, CancellationToken)"/>.
    /// </summary>
    public const string DealerOwnedNeedsVerification = "dealer-owned-needs-verification";

    /// <summary>
    /// Plan 6 Task 2: reason code of a <see cref="ConnectionWriteResult.Conflict"/> for a settings change on a
    /// <see cref="ProviderConnectionStatus.Disabled"/> connection (re-activate it first, or change the connection that replaced it).
    /// </summary>
    public const string ConnectionDisabled = "connection-disabled";

    /// <summary>Plan 5 Task 7: the config member naming a dealer-owned Twilio connection's account (required; not a secret).</summary>
    public const string AccountSidKey = "accountSid";

    /// <summary>Plan 5 Task 7: the config member recording the account the current secret was verified for (set by verification only; not a secret).</summary>
    public const string VerifiedAccountRefKey = "verifiedAccountRef";

    /// <summary>Plan 5 Task 7: the tenant-level entitlement that makes <paramref name="channel"/> dealer-owned.</summary>
    public static string DealerOwnedEntitlement(ProviderChannel channel) => channel switch
    {
        ProviderChannel.Sms => EntitlementKeys.SmsDealerOwnedAccount,
        ProviderChannel.Email => EntitlementKeys.EmailDealerOwnedAccount,
        _ => throw new ArgumentOutOfRangeException(nameof(channel), channel, "Unknown channel."),
    };

    /// <summary>
    /// Plan 5 Task 7: whether the channel's dealer-owned <b>entitlement</b> is on for the tenant now (read on the caller's context). The
    /// entitlement only permits creating a dealer-owned connection; it is used alone by <see cref="CreateAsync(PlatformDbContext, Guid, Guid?, ProviderKind, ProviderChannel, JsonElement?, ConnectionOwnership, CancellationToken)"/>
    /// and the re-activation check of <see cref="SetStatusAsync"/>. Everything else asks <see cref="IsDealerOwnedAsync"/>.
    /// </summary>
    public static Task<bool> IsDealerOwnedEntitlementAsync(PlatformDbContext db, Guid tenantId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct) =>
        EntitlementService.IsEnabledAsync(db, tenantId, null, DealerOwnedEntitlement(channel), nowUtc, ct);

    /// <summary>
    /// <b>The</b> definition of a dealer-owned channel (final review B2, ruling R14: the connection decides), shared by the allowance gate, the
    /// Twilio and SendGrid provisioning refusals, the adopt and connect actions, the email live check and the admin and ops views. The tenant's
    /// <paramref name="channel"/> is dealer-owned when it has a non-disabled dealer-owned connection for that channel, and platform-managed when
    /// it has non-disabled connections for that channel and none of them is dealer-owned; only while it has no non-disabled connection for the
    /// channel at all does the entitlement (<see cref="IsDealerOwnedEntitlementAsync"/>) decide. The connection is the fact the platform acts on;
    /// the entitlement is the intent before one exists. (At send time the resolver uses the resolved connection's own
    /// <see cref="ProviderConnection.Ownership"/>.) Read on the caller's context (bound to <paramref name="tenantId"/>).
    /// </summary>
    public static async Task<bool> IsDealerOwnedAsync(PlatformDbContext db, Guid tenantId, ProviderChannel channel, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var owners = await db.Set<ProviderConnection>().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.Channel == channel && c.Status != ProviderConnectionStatus.Disabled)
            .Select(c => c.Ownership).ToListAsync(ct);
        return owners.Count > 0
            ? owners.Contains(ConnectionOwnership.Dealer)
            : await IsDealerOwnedEntitlementAsync(db, tenantId, channel, nowUtc, ct);
    }

    /// <summary>Longest accepted credential value.</summary>
    public const int MaxCredentialLength = 512;

    /// <summary>A secret of at most this many characters gets the hint <see cref="ShortSecretHint"/> instead of its last four.</summary>
    public const int HintMinimumSecretLength = 8;

    public const string ShortSecretHint = "****";

    /// <summary>The channel a provider serves; null for a provider that has no connections (<see cref="ProviderKind.Logging"/>).</summary>
    public static ProviderChannel? ChannelOf(ProviderKind provider) => provider switch
    {
        ProviderKind.Twilio => ProviderChannel.Sms,
        ProviderKind.SendGrid => ProviderChannel.Email,
        _ => null,
    };

    /// <summary>
    /// Checks a connection's non-secret config: absent or JSON null means <c>{}</c>; otherwise a JSON object, at most
    /// <see cref="ProviderConnection.MaxConfigJsonLength"/> characters once compacted, with no property name (at any depth) that looks like a
    /// secret (<see cref="SettingsCatalog.LooksLikeSecret"/>). Returns the error message, or null with the compact JSON in <paramref name="json"/>.
    /// </summary>
    public static string? ValidateConfig(JsonElement? config, out string json)
    {
        json = "{}";
        if (config is not { } element || element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return null;
        if (element.ValueKind != JsonValueKind.Object)
            return "Must be a JSON object.";
        var compact = JsonSerializer.Serialize(element);
        if (compact.Length > ProviderConnection.MaxConfigJsonLength)
            return $"At most {ProviderConnection.MaxConfigJsonLength} characters.";
        if (FindSecretLikeKey(element) is { } key)
            return $"The key \"{key}\" looks like a secret. Credentials are set with PUT .../secret, never in config.";
        json = compact;
        return null;
    }

    private static string? FindSecretLikeKey(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (SettingsCatalog.LooksLikeSecret(property.Name))
                        return property.Name;
                    if (FindSecretLikeKey(property.Value) is { } nested)
                        return nested;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    if (FindSecretLikeKey(item) is { } nested)
                        return nested;
                return null;
            default:
                return null;
        }
    }

    /// <summary>
    /// Checks credentials against the connection's provider: Twilio needs <see cref="ProviderCredentials.TwilioAuthToken"/> (and the API key
    /// SID and secret together or not at all), SendGrid needs <see cref="ProviderCredentials.SendGridApiKey"/>; a field of the other provider
    /// is refused. Values must be non-blank, without surrounding whitespace, at most <see cref="MaxCredentialLength"/>. The first problem, or null.
    /// </summary>
    public static ConnectionWriteResult.Invalid? ValidateCredentials(ProviderKind provider, ProviderCredentials? credentials)
    {
        if (credentials is null)
            return new("credentials", "Required.");

        var fields = new (string Name, string? Value, bool Twilio)[]
        {
            ("twilioAuthToken", credentials.TwilioAuthToken, true),
            ("twilioApiKeySid", credentials.TwilioApiKeySid, true),
            ("twilioApiKeySecret", credentials.TwilioApiKeySecret, true),
            ("sendGridApiKey", credentials.SendGridApiKey, false),
        };
        foreach (var (name, value, twilio) in fields)
        {
            if (value is null)
                continue;
            if (twilio != (provider == ProviderKind.Twilio))
                return new("credentials." + name, $"Not used by a {provider} connection.");
            if (string.IsNullOrWhiteSpace(value))
                return new("credentials." + name, "Must not be blank.");
            if (value.Length > MaxCredentialLength)
                return new("credentials." + name, $"At most {MaxCredentialLength} characters.");
            if (char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || value.Any(char.IsControl))
                return new("credentials." + name, "Must not contain control characters or start or end with whitespace.");
        }

        return provider switch
        {
            ProviderKind.Twilio when credentials.TwilioAuthToken is null =>
                new("credentials.twilioAuthToken", "Required: Twilio signs webhooks with the auth token, even when sends use an API key."),
            ProviderKind.Twilio when (credentials.TwilioApiKeySid is null) != (credentials.TwilioApiKeySecret is null) =>
                new(credentials.TwilioApiKeySid is null ? "credentials.twilioApiKeySid" : "credentials.twilioApiKeySecret",
                    "The API key SID and secret go together."),
            ProviderKind.Twilio => null,
            ProviderKind.SendGrid when credentials.SendGridApiKey is null => new("credentials.sendGridApiKey", "Required."),
            ProviderKind.SendGrid => null,
            _ => new("provider", $"A {provider} connection has no credentials."),
        };
    }

    /// <summary>The last 4 characters of the primary secret (Twilio: the auth token; SendGrid: the API key) when it is longer than 8, else <c>****</c>.</summary>
    public static string Hint(ProviderKind provider, ProviderCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var primary = provider == ProviderKind.SendGrid ? credentials.SendGridApiKey : credentials.TwilioAuthToken;
        return primary is { Length: > HintMinimumSecretLength } ? primary[^4..] : ShortSecretHint;
    }

    /// <summary>The tenant's connections (RLS), tenant-level first, then by rooftop, channel and age.</summary>
    public async Task<IReadOnlyList<ProviderConnection>> ListAsync(PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        return await db.Set<ProviderConnection>().AsNoTracking()
            .OrderBy(c => c.RooftopId).ThenBy(c => c.Channel).ThenBy(c => c.CreatedAt).ThenBy(c => c.Id)
            .ToListAsync(ct);
    }

    /// <summary>Creates a platform-owned connection: <see cref="CreateAsync(PlatformDbContext, Guid, Guid?, ProviderKind, ProviderChannel, JsonElement?, ConnectionOwnership, CancellationToken)"/>.</summary>
    public Task<ConnectionWriteResult> CreateAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderKind provider, ProviderChannel channel, JsonElement? config, CancellationToken ct) =>
        CreateAsync(db, tenantId, rooftopId, provider, channel, config, ConnectionOwnership.Platform, ct);

    /// <summary>
    /// Creates a <see cref="ProviderConnectionStatus.Draft"/> connection with no secret. Twilio serves Sms and SendGrid Email
    /// (any other pairing, or the Logging provider: <see cref="ConnectionWriteResult.Invalid"/>); config as <see cref="ValidateConfig"/>.
    /// Plan 4 Task 9: the connection gets its webhook route key in the same transaction (<see cref="ProviderWebhookRouteService.EnsureAsync"/>),
    /// returned once in <see cref="ConnectionWriteResult.Ok.WebhookRouteKey"/>.
    /// <para>
    /// Plan 5 Task 7: <paramref name="ownership"/> must match the channel's mode now: <see cref="ConnectionOwnership.Dealer"/> only while the
    /// channel's dealer-owned entitlement (<see cref="DealerOwnedEntitlement"/>) is true, <see cref="ConnectionOwnership.Platform"/> only while it
    /// is false; and no non-disabled connection of the other ownership may exist for the channel (switching modes in place is not supported:
    /// disable the old connection first). Otherwise <see cref="ConnectionWriteResult.Conflict"/> <see cref="AccountModeMismatch"/>. A dealer-owned
    /// Twilio connection's config must name the dealer's account (<see cref="AccountSidKey"/>); <see cref="VerifiedAccountRefKey"/> is never
    /// accepted here (verification sets it).
    /// </para>
    /// </summary>
    public async Task<ConnectionWriteResult> CreateAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderKind provider, ProviderChannel channel, JsonElement? config,
        ConnectionOwnership ownership, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (ChannelOf(provider) is not { } expected)
            return new ConnectionWriteResult.Invalid("provider", "Must be Twilio or SendGrid.");
        if (channel != expected)
            return new ConnectionWriteResult.Invalid("channel", $"A {provider} connection serves {expected}.");
        if (ownership is not (ConnectionOwnership.Platform or ConnectionOwnership.Dealer))
            return new ConnectionWriteResult.Invalid("ownership", "Must be Platform or Dealer.");
        if (ValidateConfig(config, out var json) is { } configError)
            return new ConnectionWriteResult.Invalid("config", configError);
        using (var parsed = JsonDocument.Parse(json))
        {
            if (parsed.RootElement.TryGetProperty(VerifiedAccountRefKey, out _))
                return new ConnectionWriteResult.Invalid("config." + VerifiedAccountRefKey, "Set by key verification, never in config.");
            if (ownership == ConnectionOwnership.Dealer && provider == ProviderKind.Twilio && ProviderKeyVerifier.TwilioAccountSid(parsed.RootElement) is null)
                return new ConnectionWriteResult.Invalid("config." + AccountSidKey,
                    "Required for a dealer-owned Twilio connection: the dealer's account SID (letters and digits).");
        }
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new ConnectionWriteResult.RooftopNotFound();
        var dealerOwned = await IsDealerOwnedEntitlementAsync(db, tenantId, channel, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);
        if (dealerOwned != (ownership == ConnectionOwnership.Dealer)
            || await db.Set<ProviderConnection>().AnyAsync(
                c => c.TenantId == tenantId && c.Channel == channel && c.Ownership != ownership && c.Status != ProviderConnectionStatus.Disabled, ct))
            return new ConnectionWriteResult.Conflict(AccountModeMismatch);

        var row = new ProviderConnection
        {
            TenantId = tenantId,
            RooftopId = rooftopId,
            Provider = provider,
            Channel = channel,
            Ownership = ownership,
            ConfigJson = json,
            Status = ProviderConnectionStatus.Draft,
        };
        db.Add(row);
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.SaveChangesAsync(ct);
        var routeKey = await routes.EnsureAsync(db, tenantId, row.Id, provider, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new ConnectionWriteResult.Ok(row.Id, row.RowVersion, 0, null) { WebhookRouteKey = routeKey };
    }

    /// <summary>
    /// Stores a new version of the connection's credentials, unconditionally (provisioning and other internal callers). See
    /// <see cref="PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, byte[], CancellationToken)"/>.
    /// </summary>
    public Task<ConnectionWriteResult> PutSecretAsync(
        PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderCredentials creds, string setBy, CancellationToken ct) =>
        PutSecretAsync(db, tenantId, connectionId, creds, setBy, null, ct);

    /// <summary>
    /// Stores a new version of the connection's credentials: validates them for the connection's provider, encrypts the JSON under the tenant's
    /// data key bound to a new secret row id, runs <c>integration.usp_PutProviderConnectionSecret</c> (inserts the version, sets
    /// <c>RetiredAt</c> on the previous one), then sets the connection's <c>SecretVersion</c>, <c>SecretHint</c>, <c>SecretSetAt</c> and
    /// <c>SecretSetBy</c>, all in one transaction (the caller's, or one opened here). With <paramref name="expectedRowVersion"/>, the
    /// connection must still be at that version (else <see cref="ConnectionWriteResult.PreconditionFailed"/>, nothing stored). The previous
    /// version stays readable for webhook verification for 24 h (<see cref="ConnectionSecretReader.GetVerificationSetAsync"/>).
    /// </summary>
    public async Task<ConnectionWriteResult> PutSecretAsync(
        PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderCredentials creds, string setBy, byte[]? expectedRowVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(setBy);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the connection's tenant.");

        var row = await db.Set<ProviderConnection>().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (row is null)
            return new ConnectionWriteResult.NotFound();
        // Fix round 1 (review M2): never unverified keys on a dealer-owned connection.
        if (row.Ownership == ConnectionOwnership.Dealer)
        {
            db.Entry(row).State = EntityState.Detached;
            return new ConnectionWriteResult.Conflict(DealerOwnedNeedsVerification);
        }
        if (ValidateCredentials(row.Provider, creds) is { } invalid)
            return invalid;
        if (expectedRowVersion is not null)
        {
            if (!row.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
                return new ConnectionWriteResult.PreconditionFailed();
            db.Entry(row).Property(c => c.RowVersion).OriginalValue = expectedRowVersion;
        }

        // The AAD row id must be known before encrypting: the secret row's id is chosen here and passed to the procedure.
        var secretId = Guid.NewGuid();
        var encrypted = await encryptor.EncryptAsync(tenantId, Purposes.ProviderConnectionCredentials, secretId,
            creds.ToJson(), ct);

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        // Plan 4 Task 12 (carried from the Task 5 review): in a caller-owned transaction a lost race must not leave the procedure's new version
        // (and the retirement of the previous one) behind for the caller to commit: a savepoint taken first is rolled back to on a conflict.
        if (tx is null)
            await db.Database.CurrentTransaction!.CreateSavepointAsync(SecretSavepoint, ct);
        var stored = (await db.Database.SqlQuery<PutSecretRow>(
                $"EXEC integration.usp_PutProviderConnectionSecret @SecretId = {secretId}, @ConnectionId = {connectionId}, @Ciphertext = {encrypted.Ciphertext}, @EncryptionKeyId = {encrypted.KeyId}")
            .ToListAsync(ct)).Single();

        row.SecretVersion = stored.Version;
        row.SecretHint = Hint(row.Provider, creds);
        row.SecretSetAt = time.GetUtcNow().UtcDateTime;
        row.SecretSetBy = setBy.Length > ProviderConnection.MaxSecretSetByLength ? setBy[..ProviderConnection.MaxSecretSetByLength] : setBy;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // The procedure's insert is in the same transaction: rolled back here (own transaction) or to the savepoint (the caller's), so
            // nothing of this write survives even if the caller goes on to commit. Final fix wave (T11): only the connection row is detached
            // (it is stale); whatever else the caller tracks stays tracked.
            db.Entry(row).State = EntityState.Detached;
            if (tx is not null)
                await tx.RollbackAsync(ct);
            else
                await db.Database.CurrentTransaction!.RollbackToSavepointAsync(SecretSavepoint, ct);
            return new ConnectionWriteResult.PreconditionFailed();
        }

        if (tx is not null)
            await tx.CommitAsync(ct);
        return new ConnectionWriteResult.Ok(row.Id, row.RowVersion, row.SecretVersion, row.SecretHint);
    }

    /// <summary>
    /// Plan 5 Task 7: stores a dealer-owned connection's credentials once the provider accepted them, unconditionally (no row-version check). See
    /// <see cref="PutDealerSecretAsync(PlatformDbContext, Guid, ProviderCredentials, string, byte[], Func{ConnectionWriteResult, CancellationToken, Task}, CancellationToken)"/>.
    /// </summary>
    public Task<ConnectionWriteResult> PutDealerSecretAsync(
        PlatformDbContext db, Guid connectionId, ProviderCredentials credentials, string actor, CancellationToken ct) =>
        PutDealerSecretAsync(db, connectionId, credentials, actor, null, null, ct);

    /// <summary>
    /// Plan 5 Task 7: the secret write of a dealer-owned connection (<see cref="ConnectionOwnership.Dealer"/>; else
    /// <see cref="ConnectionWriteResult.Conflict"/> <see cref="NotDealerOwned"/>). Checks the credentials' shape
    /// (<see cref="ValidateCredentials"/>), verifies them with the provider (<see cref="ProviderKeyVerifier"/>), and only when the provider accepted
    /// them stores a new secret version as <see cref="PutSecretAsync(PlatformDbContext, Guid, Guid, ProviderCredentials, string, byte[], CancellationToken)"/>
    /// does, sets <c>LastVerifiedAt</c>, clears <c>LastError</c>, records the verified account in config (<see cref="VerifiedAccountRefKey"/>) and
    /// returns an <see cref="ProviderConnectionStatus.AuthFailed"/> connection to <see cref="ProviderConnectionStatus.Active"/>.
    /// <list type="bullet">
    /// <item>Refused by the provider (or the provider unreachable): <see cref="ConnectionWriteResult.Invalid"/> on <c>credentials</c> with the reason
    /// code; the previous secret, its version and its hint are untouched, nothing of the supplied credentials is stored, and <c>LastError</c> is
    /// set to the reason code.</item>
    /// <item>Accepted, but for another account than the current secret's (<see cref="VerifiedAccountRefKey"/>): <see cref="ConnectionWriteResult.Conflict"/>
    /// <see cref="AccountChanged"/>, nothing stored, <c>LastError</c> = <see cref="AccountChanged"/>.</item>
    /// </list>
    /// <para>
    /// <b>Locking.</b> The provider call (up to two 30 s attempts per request) is made before any transaction is open, so no lock is held across it.
    /// Then, in one short transaction opened here, the connection row is read again <c>WITH (UPDLOCK, ROWLOCK)</c>: if its secret version changed
    /// since the first read (or, with <paramref name="expectedRowVersion"/>, its row version is not that one), another write won meanwhile and this
    /// one is <see cref="ConnectionWriteResult.PreconditionFailed"/>, nothing stored. So two concurrent writes never interleave and a stale caller never
    /// overwrites a newer secret. Hence the method must be called with no transaction open on <paramref name="db"/> (else
    /// <see cref="InvalidOperationException"/>); <paramref name="beforeCommit"/> runs inside its transaction, after the change and before the commit,
    /// for every outcome that writes (Ok, refused, account changed), so a caller can add its own audit row atomically.
    /// </para>
    /// Nothing here logs, audits or returns a credential.
    /// </summary>
    public async Task<ConnectionWriteResult> PutDealerSecretAsync(
        PlatformDbContext db, Guid connectionId, ProviderCredentials credentials, string actor, byte[]? expectedRowVersion,
        Func<ConnectionWriteResult, CancellationToken, Task>? beforeCommit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("PutDealerSecretAsync calls the provider: call it with no transaction open (it opens its own after verifying).");
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("A dealer secret write needs a tenant context.");

        var read = await db.Set<ProviderConnection>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (read is null)
            return new ConnectionWriteResult.NotFound();
        if (read.Ownership != ConnectionOwnership.Dealer)
            return new ConnectionWriteResult.Conflict(NotDealerOwned);
        if (ValidateCredentials(read.Provider, credentials) is { } invalid)
            return invalid;
        if (expectedRowVersion is not null && !read.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
            return new ConnectionWriteResult.PreconditionFailed();

        KeyVerification verification;
        using (var config = JsonDocument.Parse(string.IsNullOrWhiteSpace(read.ConfigJson) ? "{}" : read.ConfigJson))
        {
            if (read.Provider == ProviderKind.Twilio && ProviderKeyVerifier.TwilioAccountSid(config.RootElement) is null)
                return new ConnectionWriteResult.Invalid("config." + AccountSidKey, "The connection's config does not name the dealer's Twilio account.");
            verification = await verifier.VerifyAsync(read.Provider, config.RootElement, credentials, ct);
        }

        // Encrypted before the lock (the AAD row id is chosen here, as in PutSecretAsync); discarded unless stored.
        var secretId = Guid.NewGuid();
        var encrypted = verification is KeyVerification.Ok
            ? await encryptor.EncryptAsync(tenantId, Purposes.ProviderConnectionCredentials, secretId, credentials.ToJson(), ct)
            : null;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var row = await db.Set<ProviderConnection>()
            .FromSql($"SELECT * FROM integration.ProviderConnection WITH (UPDLOCK, ROWLOCK) WHERE Id = {connectionId}")
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return new ConnectionWriteResult.NotFound();
        if (row.SecretVersion != read.SecretVersion || row.Ownership != ConnectionOwnership.Dealer
            || (expectedRowVersion is not null && !row.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
            || (verification is KeyVerification.Ok verified && row.Provider == ProviderKind.Twilio && !LockedAccountIs(row, verified.AccountRef)))
        {
            db.Entry(row).State = EntityState.Detached;
            return new ConnectionWriteResult.PreconditionFailed();
        }

        ConnectionWriteResult result;
        if (verification is KeyVerification.Rejected rejected)
        {
            row.LastError = LastErrorOf(rejected.ReasonCode);
            await db.SaveChangesAsync(ct);
            result = new ConnectionWriteResult.Invalid("credentials", rejected.ReasonCode);
        }
        else
        {
            var accountRef = ((KeyVerification.Ok)verification).AccountRef;
            var config = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(row.ConfigJson) ? "{}" : row.ConfigJson) as System.Text.Json.Nodes.JsonObject
                         ?? new System.Text.Json.Nodes.JsonObject();
            var recorded = config[VerifiedAccountRefKey] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
            if (row.SecretVersion > 0 && recorded is not null && !string.Equals(recorded, accountRef, StringComparison.Ordinal))
            {
                row.LastError = AccountChanged;
                await db.SaveChangesAsync(ct);
                result = new ConnectionWriteResult.Conflict(AccountChanged);
            }
            else
            {
                config[VerifiedAccountRefKey] = accountRef;
                using (var document = JsonDocument.Parse(config.ToJsonString()))
                {
                    if (ValidateConfig(document.RootElement, out var json) is { } error)
                        throw new InvalidOperationException("The verified connection config is not valid: " + error);
                    row.ConfigJson = json;
                }

                var stored = (await db.Database.SqlQuery<PutSecretRow>(
                        $"EXEC integration.usp_PutProviderConnectionSecret @SecretId = {secretId}, @ConnectionId = {connectionId}, @Ciphertext = {encrypted!.Ciphertext}, @EncryptionKeyId = {encrypted.KeyId}")
                    .ToListAsync(ct)).Single();
                var now = time.GetUtcNow().UtcDateTime;
                row.SecretVersion = stored.Version;
                row.SecretHint = Hint(row.Provider, credentials);
                row.SecretSetAt = now;
                row.SecretSetBy = actor.Length > ProviderConnection.MaxSecretSetByLength ? actor[..ProviderConnection.MaxSecretSetByLength] : actor;
                row.LastVerifiedAt = now;
                row.LastError = null;
                if (row.Status == ProviderConnectionStatus.AuthFailed)
                    row.Status = ProviderConnectionStatus.Active;
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
                {
                    // Back to Active collides with another connection made active meanwhile: nothing of this write is kept.
                    db.Entry(row).State = EntityState.Detached;
                    await tx.RollbackAsync(ct);
                    return new ConnectionWriteResult.Conflict(
                        "Another connection is already active for this rooftop (or the tenant) and channel; disable it first.");
                }
                result = new ConnectionWriteResult.Ok(row.Id, row.RowVersion, row.SecretVersion, row.SecretHint);
            }
        }

        if (beforeCommit is not null)
            await beforeCommit(result, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    /// <summary>Fix round 1 (review M1): whether the locked row's config still names the Twilio account the keys were verified for.</summary>
    private static bool LockedAccountIs(ProviderConnection row, string accountRef)
    {
        using var config = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.ConfigJson) ? "{}" : row.ConfigJson);
        return string.Equals(ProviderKeyVerifier.TwilioAccountSid(config.RootElement), accountRef, StringComparison.Ordinal);
    }

    private static string LastErrorOf(string reasonCode) =>
        reasonCode.Length > ProviderConnection.MaxLastErrorLength ? reasonCode[..ProviderConnection.MaxLastErrorLength] : reasonCode;

    /// <summary>
    /// An operator's status change: only <see cref="ProviderConnectionStatus.Active"/> or <see cref="ProviderConnectionStatus.Disabled"/>
    /// (Draft is the initial state, AuthFailed is set by the senders). Activating needs a secret, and fails with
    /// <see cref="ConnectionWriteResult.Conflict"/> while another connection is active for the same tenant-or-rooftop and channel. With
    /// <paramref name="expectedRowVersion"/>, the connection must still be at that version. Activating also ensures the connection has a
    /// webhook route key (Plan 4 Task 9 fix round 1, M8), in the same transaction. Final review B2: re-activating a Disabled connection whose
    /// ownership conflicts with the channel's current mode (another non-disabled connection of the other ownership, or, with none, the
    /// dealer-owned entitlement) is refused with <see cref="AccountModeMismatch"/>.
    /// </summary>
    public async Task<ConnectionWriteResult> SetStatusAsync(
        PlatformDbContext db, Guid connectionId, ProviderConnectionStatus status, byte[]? expectedRowVersion, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (status is not (ProviderConnectionStatus.Active or ProviderConnectionStatus.Disabled))
            return new ConnectionWriteResult.Invalid("status", "An operator may set Active or Disabled.");

        var row = await db.Set<ProviderConnection>().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (row is null)
            return new ConnectionWriteResult.NotFound();
        if (expectedRowVersion is not null)
        {
            if (!row.RowVersion.AsSpan().SequenceEqual(expectedRowVersion))
                return new ConnectionWriteResult.PreconditionFailed();
            db.Entry(row).Property(c => c.RowVersion).OriginalValue = expectedRowVersion;
        }
        if (status == ProviderConnectionStatus.Active && row.SecretVersion == 0)
            return new ConnectionWriteResult.Invalid("status", "Set the connection's secret before activating it.");
        // Final review B2: re-activating a Disabled connection is checked as creating one is. The channel's current mode is its other
        // non-disabled connections' ownership (the connection decides), else the entitlement; a connection of the other mode is refused.
        if (status == ProviderConnectionStatus.Active && row.Status == ProviderConnectionStatus.Disabled
            && await ConflictsWithModeAsync(db, row, ct))
            return new ConnectionWriteResult.Conflict(AccountModeMismatch);

        row.Status = status;
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return new ConnectionWriteResult.PreconditionFailed();
        }
        catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
        {
            db.ChangeTracker.Clear();
            return new ConnectionWriteResult.Conflict("Another connection is already active for this rooftop (or the tenant) and channel; disable it first.");
        }

        // Fix round 1 (M8): a connection created before route keys existed gets one when activated (idempotent; the key is shown nowhere
        // here: provisioning rotates with CreateAsync to get one it can configure).
        string? routeKey = null;
        if (status == ProviderConnectionStatus.Active)
            routeKey = await routes.EnsureAsync(db, row.TenantId, row.Id, row.Provider, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new ConnectionWriteResult.Ok(row.Id, row.RowVersion, row.SecretVersion, row.SecretHint) { WebhookRouteKey = routeKey };
    }

    /// <summary>
    /// Final review B2: whether <paramref name="row"/> (not counted itself) conflicts with its channel's current mode: another non-disabled
    /// connection of the other ownership exists, or no other non-disabled connection exists and the entitlement says the other mode.
    /// </summary>
    private async Task<bool> ConflictsWithModeAsync(PlatformDbContext db, ProviderConnection row, CancellationToken ct)
    {
        var others = await db.Set<ProviderConnection>().AsNoTracking()
            .Where(c => c.TenantId == row.TenantId && c.Channel == row.Channel && c.Id != row.Id && c.Status != ProviderConnectionStatus.Disabled)
            .Select(c => c.Ownership).ToListAsync(ct);
        if (others.Count > 0)
            return others.Any(o => o != row.Ownership);
        var entitled = await IsDealerOwnedEntitlementAsync(db, row.TenantId, row.Channel, EntitlementService.ToUtc(time.GetUtcNow().UtcDateTime), ct);
        return entitled != (row.Ownership == ConnectionOwnership.Dealer);
    }

    private const string SecretSavepoint = "dp_put_connection_secret";

    /// <summary>
    /// Plan 4 Task 12 (ruling 6): the provider refused the connection's credentials during provisioning or reconciliation (Twilio 401): status
    /// <see cref="ProviderConnectionStatus.AuthFailed"/> and <c>LastError</c> = <paramref name="reasonCode"/> (a code, never provider text). In the
    /// caller's transaction, unconditionally; a Disabled connection stays Disabled. Final review B10: only an Active connection becomes AuthFailed
    /// (and so returns to Active on the next verified key PUT); a Draft connection stays Draft with the code as its <c>LastError</c>, so new keys
    /// never switch on a connection staff had not switched on. False when there is no such connection.
    /// </summary>
    public async Task<bool> MarkAuthFailedAsync(PlatformDbContext db, Guid connectionId, string reasonCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        var row = await db.Set<ProviderConnection>().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (row is null)
            return false;
        if (row.Status == ProviderConnectionStatus.Active)
            row.Status = ProviderConnectionStatus.AuthFailed;
        row.LastError = LastErrorOf(reasonCode);
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Plan 4 Task 12: sets top-level members of the connection's non-secret config (provisioning records the subaccount and messaging service
    /// SIDs here), keeping the others; checked as <see cref="ValidateConfig"/>. In the caller's transaction, unconditionally (callers serialise).
    /// </summary>
    /// <exception cref="InvalidOperationException">The result is not a valid config (a secret-looking key, too long).</exception>
    public async Task SetConfigValuesAsync(PlatformDbContext db, Guid connectionId, IReadOnlyDictionary<string, string> values, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(values);
        var row = await db.Set<ProviderConnection>().SingleAsync(c => c.Id == connectionId, ct);
        var node = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(row.ConfigJson) ? "{}" : row.ConfigJson) as System.Text.Json.Nodes.JsonObject
                   ?? new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, value) in values)
            node[key] = value;
        using var document = JsonDocument.Parse(node.ToJsonString());
        if (ValidateConfig(document.RootElement, out var json) is { } error)
            throw new InvalidOperationException("The provisioned connection config is not valid: " + error);
        row.ConfigJson = json;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The config member that says the provider answers STOP itself (<see cref="ProviderConnectionContext.ProviderHandlesStopReply"/>).</summary>
    public const string ProviderHandlesStopReplyKey = "providerHandlesStopReply";

    /// <summary>
    /// Plan 6 Task 2: a connection's STOP-reply setting as the connection lists show it: for a Twilio connection whether its config's
    /// <see cref="ProviderHandlesStopReplyKey"/> is JSON <c>true</c> (read exactly as the senders read it, so a missing member, a string or
    /// unreadable config is false); null for any other provider (the setting does not exist there).
    /// </summary>
    public static bool? ProviderHandlesStopReplyOf(ProviderConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Provider != ProviderKind.Twilio)
            return null;
        try
        {
            using var config = JsonDocument.Parse(string.IsNullOrWhiteSpace(connection.ConfigJson) ? "{}" : connection.ConfigJson);
            return config.RootElement.ValueKind == JsonValueKind.Object
                   && config.RootElement.TryGetProperty(ProviderHandlesStopReplyKey, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Plan 6 Task 2: an operator changes a Twilio connection's "provider handles STOP replies" setting after creation. Sets the
    /// <see cref="ProviderHandlesStopReplyKey"/> member of the config to the JSON boolean <paramref name="value"/> and changes nothing else (no
    /// other config member, nor the secret, its version or hint, the status or the ownership). Platform-owned and dealer-owned connections
    /// alike, in any status but <see cref="ProviderConnectionStatus.Disabled"/> (<see cref="ConnectionWriteResult.Conflict"/>
    /// <see cref="ConnectionDisabled"/>); any other provider is <see cref="ConnectionWriteResult.Invalid"/> on <c>providerHandlesStopReply</c>; a
    /// stored config that is not a readable JSON object is <see cref="ConnectionWriteResult.Invalid"/> on <c>config</c> (nothing written). On
    /// success the Ok result's row version equals <paramref name="ifMatch"/> exactly when nothing changed.
    /// <para>
    /// In the caller's transaction (or one opened here) the row is read <c>WITH (UPDLOCK, ROWLOCK)</c> and must still be at
    /// <paramref name="ifMatch"/> (else <see cref="ConnectionWriteResult.PreconditionFailed"/>); the save is guarded by the row version too.
    /// When the value changes, an <c>Ops:SetProviderHandlesStopReply</c> audit row names <paramref name="actor"/> (the operator), the old and new
    /// value and <paramref name="reason"/>; the entity row is audited by the interceptor with the caller's actor. When the setting already has
    /// that value nothing is written or audited and the result carries the current row version. The connection row is detached on every
    /// outcome other than a write the caller commits. Never reads, audits or returns a secret.
    /// </para>
    /// </summary>
    public async Task<ConnectionWriteResult> SetProviderHandlesStopReplyAsync(
        PlatformDbContext db, Guid connectionId, bool value, string reason, byte[] ifMatch, string actor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(ifMatch);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var row = await db.Set<ProviderConnection>()
            .FromSql($"SELECT * FROM integration.ProviderConnection WITH (UPDLOCK, ROWLOCK) WHERE Id = {connectionId}")
            .SingleOrDefaultAsync(ct);
        if (row is null)
            return new ConnectionWriteResult.NotFound();

        ConnectionWriteResult? refused = null;
        if (row.Provider != ProviderKind.Twilio)
            refused = new ConnectionWriteResult.Invalid(ProviderHandlesStopReplyKey, "Only a Twilio connection has this setting.");
        else if (!row.RowVersion.AsSpan().SequenceEqual(ifMatch))
            refused = new ConnectionWriteResult.PreconditionFailed();
        else if (row.Status == ProviderConnectionStatus.Disabled)
            refused = new ConnectionWriteResult.Conflict(ConnectionDisabled);
        if (refused is not null)
        {
            db.Entry(row).State = EntityState.Detached;
            return refused;
        }

        var old = ProviderHandlesStopReplyOf(row) ?? false;
        System.Text.Json.Nodes.JsonObject? config;
        try
        {
            config = System.Text.Json.Nodes.JsonNode.Parse(string.IsNullOrWhiteSpace(row.ConfigJson) ? "{}" : row.ConfigJson) as System.Text.Json.Nodes.JsonObject;
        }
        catch (JsonException)
        {
            config = null;
        }
        if (config is null)
        {
            // Unreadable or not an object (the readers treat it as "off"): refused, nothing written; fix the config first.
            db.Entry(row).State = EntityState.Detached;
            return new ConnectionWriteResult.Invalid("config", "The connection's stored config is not a JSON object; it cannot be changed here.");
        }
        // Already a JSON boolean with that value: nothing to write (a string "true" or another kind is rewritten as a real boolean).
        if (config[ProviderHandlesStopReplyKey] is System.Text.Json.Nodes.JsonValue current && current.GetValueKind() == (value ? JsonValueKind.True : JsonValueKind.False))
        {
            var unchanged = new ConnectionWriteResult.Ok(row.Id, row.RowVersion, row.SecretVersion, row.SecretHint);
            db.Entry(row).State = EntityState.Detached;
            if (tx is not null)
                await tx.CommitAsync(ct);
            return unchanged;
        }

        config[ProviderHandlesStopReplyKey] = value;
        using (var document = JsonDocument.Parse(config.ToJsonString()))
        {
            if (ValidateConfig(document.RootElement, out var json) is { } error)
            {
                db.Entry(row).State = EntityState.Detached;
                return new ConnectionWriteResult.Invalid("config", error);
            }
            row.ConfigJson = json;
        }
        db.Entry(row).Property(c => c.RowVersion).OriginalValue = ifMatch;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.Entry(row).State = EntityState.Detached;
            return new ConnectionWriteResult.PreconditionFailed();
        }

        await db.AuditActionAsync(nameof(ProviderConnection), row.Id, AuditSettings.OpsPrefix + "SetProviderHandlesStopReply",
            JsonSerializer.Serialize(new { Operator = actor, OldValue = old, NewValue = value, Reason = reason.Trim() }, AuditSettings.Json), ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return new ConnectionWriteResult.Ok(row.Id, row.RowVersion, row.SecretVersion, row.SecretHint);
    }

    /// <summary>The row <c>integration.usp_PutProviderConnectionSecret</c> returns.</summary>
    internal sealed class PutSecretRow
    {
        public Guid SecretId { get; set; }
        public int Version { get; set; }
    }
}
