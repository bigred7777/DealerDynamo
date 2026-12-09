using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>A resolved webhook route key: the tenant, connection and provider it belongs to.</summary>
public sealed record ProviderWebhookRouteMatch(Guid TenantId, Guid ConnectionId, ProviderKind Provider);

/// <summary>
/// Webhook route keys (Plan 4 Task 9, spec 7.4): each provider connection gets a random 128-bit key, written in base64url into its callback
/// URLs (<c>/webhooks/twilio/{routeKey}/sms|status</c>). <c>integration.ProviderWebhookRoute</c> stores its SHA-256 (the pre-tenant lookup)
/// and the key encrypted under the tenant's data key (the send adapter puts it into each message's status callback URL). A connection has
/// at most one active key: <see cref="CreateAsync(PlatformDbContext, Guid, Guid, ProviderKind, CancellationToken)"/> issues a new one and
/// retires the previous one (rotation; the old key still resolves for <see cref="DefaultRetiredGrace"/>, configurable), <see cref="EnsureAsync"/> issues one only when the connection
/// has none (the connection-creation hook). Task 12's provisioning rotates in two phases so the live key is never retired before the provider
/// has the new URLs: <see cref="StageAsync"/> stores a staged key (it routes, the active key stays active), and <see cref="PromoteAsync"/> makes
/// it active once the provider confirms (only a staged key of that connection still within the grace can be promoted). Stateless apart from a short cache of decrypted keys (singleton). Logs nothing; a key is never logged.
/// </summary>
public sealed class ProviderWebhookRouteService(IFieldEncryptor encryptor, IMemoryCache cache, Func<Guid, PlatformDbContext>? contexts = null)
{
    /// <summary>Random bytes in a key (128 bits).</summary>
    public const int KeyBytes = 16;

    /// <summary>How long a decrypted key stays cached for the send adapter (like connection secrets: at most 5 minutes).</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Fix round 1 (M6): how long a retired key keeps resolving (setting; default <see cref="DefaultRetiredGrace"/>).</summary>
    public const string RetiredGraceKey = "Webhooks:RetiredRouteKeyGrace";

    /// <summary>7 days: delivery receipts can arrive long after a rotation; a route key only routes (the signature is still verified).</summary>
    public static readonly TimeSpan DefaultRetiredGrace = TimeSpan.FromDays(7);

    /// <summary><see cref="RetiredGraceKey"/>: a time span from 1 hour to 90 days, default <see cref="DefaultRetiredGrace"/>.</summary>
    /// <exception cref="InvalidOperationException">Set but not such a time span (names the setting, never the value).</exception>
    public static TimeSpan RetiredGrace(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var raw = configuration[RetiredGraceKey];
        if (string.IsNullOrWhiteSpace(raw))
            return DefaultRetiredGrace;
        return TimeSpan.TryParse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var value)
               && value >= TimeSpan.FromHours(1) && value <= TimeSpan.FromDays(90)
            ? value
            : throw new InvalidOperationException($"Setting '{RetiredGraceKey}' must be a time span from 1 hour to 90 days.");
    }

    /// <summary>The SHA-256 of a key's UTF-8 text: what the route table is keyed by.</summary>
    public static byte[] Hash(string routeKey)
    {
        ArgumentNullException.ThrowIfNull(routeKey);
        return SHA256.HashData(Encoding.UTF8.GetBytes(routeKey));
    }

    /// <summary>Whether <paramref name="routeKey"/> has the shape of a key (base64url of <see cref="KeyBytes"/> bytes), so garbage never reaches the database.</summary>
    public static bool IsWellFormed(string? routeKey) =>
        routeKey is { Length: 22 } && routeKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// Issues a new key for the connection as the tenant of <paramref name="db"/> (joins its transaction), retiring the previous one; returns
    /// the key. The connection must be the tenant's and belong to <paramref name="provider"/>.
    /// </summary>
    public async Task<string> CreateAsync(PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderKind provider, CancellationToken ct) =>
        (await StoreAsync(db, tenantId, connectionId, provider, onlyIfNone: false, ct))!;

    /// <summary>
    /// Issues a new key for the connection on a new context of its own (the brief's form, for callers without a context; needs the host's
    /// tenant context factory). See <see cref="CreateAsync(PlatformDbContext, Guid, Guid, ProviderKind, CancellationToken)"/>.
    /// </summary>
    public async Task<string> CreateAsync(Guid tenantId, Guid connectionId, ProviderKind provider, CancellationToken ct)
    {
        var open = contexts ?? throw new InvalidOperationException("No tenant context factory is registered.");
        await using var db = open(tenantId);
        return await CreateAsync(db, tenantId, connectionId, provider, ct);
    }

    /// <summary>
    /// Issues a key only when the connection has no active one (idempotent per connection): the new key, or null when one already exists
    /// (whose text cannot be returned here: see <see cref="GetActiveKeyAsync"/>).
    /// </summary>
    public Task<string?> EnsureAsync(PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderKind provider, CancellationToken ct) =>
        StoreAsync(db, tenantId, connectionId, provider, onlyIfNone: true, ct);

    /// <summary>
    /// Plan 4 Task 12 fix round 1, phase 1 of a rotation the provider must confirm: stores a new key as <b>staged</b> (it resolves for the retired
    /// grace, so callbacks sent to it already route) while the connection's active key stays active. Returns the staged key's row id (for
    /// <see cref="PromoteAsync"/>) and the key. A staged key never promoted ages out after the grace.
    /// </summary>
    public async Task<(Guid Id, string Key)> StageAsync(PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderKind provider, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the connection's tenant.");
        var key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(KeyBytes));
        var id = Guid.NewGuid();
        var encrypted = await encryptor.EncryptAsync(tenantId, Purposes.ProviderWebhookRouteKey, id, key, ct);
        var hash = Hash(key);
        await db.Database.SqlQuery<CreatedRow>($"""
                EXEC integration.usp_CreateProviderWebhookRoute @Id = {id}, @KeyHash = {hash}, @ConnectionId = {connectionId},
                    @Provider = {provider.ToString()}, @KeyCiphertext = {encrypted.Ciphertext}, @EncryptionKeyId = {encrypted.KeyId}, @Stage = {true}
                """).ToListAsync(ct);
        return (id, key);
    }

    /// <summary>
    /// Phase 2: makes the staged key <paramref name="stagedId"/> the connection's active key and retires the previous one (which still resolves for
    /// the grace), in the caller's transaction or its own.
    /// </summary>
    /// <exception cref="Microsoft.Data.SqlClient.SqlException">Error 50044: <paramref name="stagedId"/> is not a staged key of the connection within
    /// <paramref name="retiredGrace"/> (default <see cref="DefaultRetiredGrace"/>).</exception>
    public async Task PromoteAsync(
        PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderKind provider, Guid stagedId, CancellationToken ct, TimeSpan? retiredGrace = null)
    {
        var hours = (int)Math.Ceiling((retiredGrace ?? DefaultRetiredGrace).TotalHours);
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the connection's tenant.");
        await db.Database.SqlQuery<CreatedRow>(
            $"EXEC integration.usp_CreateProviderWebhookRoute @ConnectionId = {connectionId}, @Provider = {provider.ToString()}, @PromoteId = {stagedId}, @RetiredGraceHours = {hours}")
            .ToListAsync(ct);
        cache.Remove(new CacheKey(tenantId, connectionId));
    }

    private async Task<string?> StoreAsync(
        PlatformDbContext db, Guid tenantId, Guid connectionId, ProviderKind provider, bool onlyIfNone, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the connection's tenant.");
        var key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(KeyBytes));
        var id = Guid.NewGuid();
        var encrypted = await encryptor.EncryptAsync(tenantId, Purposes.ProviderWebhookRouteKey, id, key, ct);
        var hash = Hash(key);
        var created = (await db.Database.SqlQuery<CreatedRow>($"""
                EXEC integration.usp_CreateProviderWebhookRoute @Id = {id}, @KeyHash = {hash}, @ConnectionId = {connectionId},
                    @Provider = {provider.ToString()}, @KeyCiphertext = {encrypted.Ciphertext}, @EncryptionKeyId = {encrypted.KeyId},
                    @OnlyIfNone = {onlyIfNone}
                """).ToListAsync(ct)).Single().Created;
        if (!created)
            return null;
        cache.Remove(new CacheKey(tenantId, connectionId));
        return key;
    }

    /// <summary>
    /// The connection's active key (decrypted; cached for at most <see cref="CacheLifetime"/>), or null when it has none. Reads through
    /// <c>integration.usp_GetProviderWebhookRouteKey</c> on a new context bound to <paramref name="tenantId"/>.
    /// </summary>
    /// <exception cref="CryptographicException">The stored key does not decrypt.</exception>
    public async Task<string?> GetActiveKeyAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        if (cache.TryGetValue(new CacheKey(tenantId, connectionId), out var hit) && hit is string cached)
            return cached;
        var open = contexts ?? throw new InvalidOperationException("No tenant context factory is registered.");
        await using var db = open(tenantId);
        var row = (await db.Database.SqlQuery<KeyRow>($"EXEC integration.usp_GetProviderWebhookRouteKey @ConnectionId = {connectionId}")
            .ToListAsync(ct)).FirstOrDefault();
        if (row is null)
            return null;
        var key = await encryptor.DecryptAsync(tenantId, Purposes.ProviderWebhookRouteKey, row.Id, new EncryptedValue(row.KeyCiphertext, row.EncryptionKeyId), ct);
        cache.Set(new CacheKey(tenantId, connectionId), key, CacheLifetime);
        return key;
    }

    /// <summary>
    /// Patch after re-review (I1): the row id of the connection's active route key, read on <paramref name="db"/> (its tenant, in its
    /// transaction if one is open) through <c>integration.usp_GetProviderWebhookRouteKey</c>; null when the connection has none. Nothing is decrypted.
    /// </summary>
    public static async Task<Guid?> ActiveRouteIdAsync(PlatformDbContext db, Guid connectionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var rows = await db.Database.SqlQuery<KeyRow>($"EXEC integration.usp_GetProviderWebhookRouteKey @ConnectionId = {connectionId}").ToListAsync(ct);
        return rows.Count == 0 ? null : rows[0].Id;
    }

    /// <summary>
    /// The route of <paramref name="routeKey"/>, pre-tenant: the procedure reads the table outside RLS, so the webhook endpoints call it on a
    /// context with no tenant. (Final review B4: the adopt actions also call it on their tenant-bound context, only to compare the connection id
    /// with their own; nothing else of the match is used or kept.) Null for a malformed, unknown or long-retired key (retired more than <paramref name="retiredGrace"/> ago, default
    /// <see cref="DefaultRetiredGrace"/>).
    /// </summary>
    public static async Task<ProviderWebhookRouteMatch?> ResolveAsync(
        PlatformDbContext preTenantDb, string? routeKey, CancellationToken ct, TimeSpan? retiredGrace = null)
    {
        ArgumentNullException.ThrowIfNull(preTenantDb);
        if (!IsWellFormed(routeKey))
            return null;
        var hash = Hash(routeKey!);
        var hours = (int)Math.Ceiling((retiredGrace ?? DefaultRetiredGrace).TotalHours);
        var rows = await preTenantDb.Database.SqlQuery<RouteRow>(
            $"EXEC integration.usp_ResolveProviderWebhook @KeyHash = {hash}, @RetiredGraceHours = {hours}").ToListAsync(ct);
        return rows.Count == 1 && Enum.TryParse<ProviderKind>(rows[0].Provider, out var provider)
            ? new ProviderWebhookRouteMatch(rows[0].TenantId, rows[0].ConnectionId, provider)
            : null;
    }

    private readonly record struct CacheKey(Guid TenantId, Guid ConnectionId);

    internal sealed class CreatedRow
    {
        public bool Created { get; set; }
    }

    internal sealed class KeyRow
    {
        public Guid Id { get; set; }
        public byte[] KeyCiphertext { get; set; } = [];
        public string EncryptionKeyId { get; set; } = "";
    }

    internal sealed class RouteRow
    {
        public Guid TenantId { get; set; }
        public Guid ConnectionId { get; set; }
        public string Provider { get; set; } = "";
    }
}
