using System.Text.Json;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Data;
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

    /// <summary>Another connection is already active for the same tenant-or-rooftop and channel (409).</summary>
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
public sealed class ProviderConnectionService(IFieldEncryptor encryptor, TimeProvider time, ProviderWebhookRouteService routes)
{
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

    /// <summary>
    /// Creates a <see cref="ProviderConnectionStatus.Draft"/>, platform-owned connection with no secret. Twilio serves Sms and SendGrid Email
    /// (any other pairing, or the Logging provider: <see cref="ConnectionWriteResult.Invalid"/>); config as <see cref="ValidateConfig"/>.
    /// Plan 4 Task 9: the connection gets its webhook route key in the same transaction (<see cref="ProviderWebhookRouteService.EnsureAsync"/>),
    /// returned once in <see cref="ConnectionWriteResult.Ok.WebhookRouteKey"/>.
    /// </summary>
    public async Task<ConnectionWriteResult> CreateAsync(
        PlatformDbContext db, Guid tenantId, Guid? rooftopId, ProviderKind provider, ProviderChannel channel, JsonElement? config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (ChannelOf(provider) is not { } expected)
            return new ConnectionWriteResult.Invalid("provider", "Must be Twilio or SendGrid.");
        if (channel != expected)
            return new ConnectionWriteResult.Invalid("channel", $"A {provider} connection serves {expected}.");
        if (ValidateConfig(config, out var json) is { } configError)
            return new ConnectionWriteResult.Invalid("config", configError);
        if (rooftopId is { } r && !await db.Set<Rooftop>().AnyAsync(x => x.Id == r, ct))
            return new ConnectionWriteResult.RooftopNotFound();

        var row = new ProviderConnection
        {
            TenantId = tenantId,
            RooftopId = rooftopId,
            Provider = provider,
            Channel = channel,
            Ownership = ConnectionOwnership.Platform,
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
    /// An operator's status change: only <see cref="ProviderConnectionStatus.Active"/> or <see cref="ProviderConnectionStatus.Disabled"/>
    /// (Draft is the initial state, AuthFailed is set by the senders). Activating needs a secret, and fails with
    /// <see cref="ConnectionWriteResult.Conflict"/> while another connection is active for the same tenant-or-rooftop and channel. With
    /// <paramref name="expectedRowVersion"/>, the connection must still be at that version. Activating also ensures the connection has a
    /// webhook route key (Plan 4 Task 9 fix round 1, M8), in the same transaction.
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

    private const string SecretSavepoint = "dp_put_connection_secret";

    /// <summary>
    /// Plan 4 Task 12 (ruling 6): the provider refused the connection's credentials during provisioning or reconciliation (Twilio 401): status
    /// <see cref="ProviderConnectionStatus.AuthFailed"/> and <c>LastError</c> = <paramref name="reasonCode"/> (a code, never provider text). In the
    /// caller's transaction, unconditionally; a Disabled connection stays Disabled. False when there is no such connection.
    /// </summary>
    public async Task<bool> MarkAuthFailedAsync(PlatformDbContext db, Guid connectionId, string reasonCode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(reasonCode);
        var row = await db.Set<ProviderConnection>().SingleOrDefaultAsync(c => c.Id == connectionId, ct);
        if (row is null)
            return false;
        if (row.Status != ProviderConnectionStatus.Disabled)
            row.Status = ProviderConnectionStatus.AuthFailed;
        row.LastError = reasonCode.Length > ProviderConnection.MaxLastErrorLength ? reasonCode[..ProviderConnection.MaxLastErrorLength] : reasonCode;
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

    /// <summary>The row <c>integration.usp_PutProviderConnectionSecret</c> returns.</summary>
    internal sealed class PutSecretRow
    {
        public Guid SecretId { get; set; }
        public int Version { get; set; }
    }
}
