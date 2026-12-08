using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Data;
using DealerPlatform.Data.Integration;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>No readable secret for the connection and version in this tenant (never set, retired more than 24 h ago, or another tenant's). Ids only.</summary>
public sealed class ConnectionSecretNotFoundException(Guid connectionId, int secretVersion)
    : Exception($"Connection {connectionId} has no readable secret version {secretVersion}.")
{
    public Guid ConnectionId { get; } = connectionId;
    public int SecretVersion { get; } = secretVersion;
}

/// <summary>
/// The only code that decrypts provider connection secrets (Plan 4 Task 5, spec 7.3). Reads the ciphertext through
/// <c>integration.usp_GetProviderConnectionSecret</c> on a NEW dp_app context bound to the tenant asked for (the table is ProcOnly), decrypts
/// it through <see cref="SensitiveFieldReader"/> (purpose <see cref="Purposes.ProviderConnectionCredentials"/>, row id = the secret row's
/// <c>Id</c>), which writes the audit row <c>Read:Credentials</c> on the connection before anything is handed out.
/// <para>
/// Cache: decrypted credentials are held in <see cref="IMemoryCache"/> for at most <see cref="CacheLifetime"/> (absolute), keyed by
/// (tenant, connection, secret version), so the read audit is written once per cache load, not per send; a rotation changes the version and
/// so misses the cache. The cached form is the credential JSON as a UTF-8 <c>byte[]</c>, zeroed on eviction (expiry, replacement or
/// removal; <see cref="IMemoryCache"/> evicts expired entries lazily, on access or its periodic scan). Each caller gets a fresh
/// <see cref="ProviderCredentials"/>: its <c>string</c>s, like the plaintext <see cref="IFieldEncryptor.DecryptAsync"/> returns, are immutable
/// and cannot be zeroed; they live only as long as the caller holds them (HTTP clients take strings anyway).
/// </para>
/// <para>
/// Used by the provider adapters and webhook verification (later tasks), in the API and the Workers; never by an endpoint on behalf of an
/// impersonating operator. Logs ids and exception types only.
/// </para>
/// </summary>
public sealed partial class ConnectionSecretReader
{
    /// <summary>How long decrypted credentials stay cached (global constraint: at most 5 minutes).</summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private readonly Func<Guid, PlatformDbContext> _contexts;
    private readonly SensitiveFieldReader _fields;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ConnectionSecretReader> _logger;
    private readonly ISecretAccessGuard _guard;

    /// <param name="contexts">Creates a dp_app context scoped to the given tenant (RLS applies); the reader disposes each one.</param>
    /// <param name="guard">Plan 4 Task 9: refuses every read while an operator is impersonating (API); null means always allowed (Workers).</param>
    public ConnectionSecretReader(
        Func<Guid, PlatformDbContext> contexts, IFieldEncryptor encryptor, IMemoryCache cache, ILogger<ConnectionSecretReader> logger,
        ISecretAccessGuard? guard = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _fields = new SensitiveFieldReader(encryptor ?? throw new ArgumentNullException(nameof(encryptor)));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _guard = guard ?? new AlwaysAllowSecretAccess();
    }

    /// <summary>Plan 4 Task 9 (carried requirement): no secret is read, from the cache or the database, while an operator impersonates.</summary>
    private void RequireAccess(Guid connectionId)
    {
        if (_guard.MayReadSecrets)
            return;
        LogRefused(_logger, connectionId);
        throw new SecretAccessDeniedException(connectionId);
    }

    /// <summary>
    /// The credentials of <paramref name="secretVersion"/> of the connection (the connection's <c>SecretVersion</c>, as carried by
    /// <see cref="ProviderConnectionContext"/>): from the cache, else decrypted (and audited) and cached.
    /// </summary>
    /// <exception cref="ConnectionSecretNotFoundException">No such readable version in this tenant.</exception>
    /// <exception cref="CryptographicException">The stored value does not decrypt (tampered, or copied from another row); nothing is cached or audited.</exception>
    /// <exception cref="SecretAccessDeniedException">An operator is impersonating (<see cref="ISecretAccessGuard"/>).</exception>
    public async Task<ProviderCredentials> GetAsync(Guid tenantId, Guid connectionId, int secretVersion, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        RequireAccess(connectionId);
        if (secretVersion < 1)
            throw new ConnectionSecretNotFoundException(connectionId, secretVersion);
        if (TryGetCached(new CacheKey(tenantId, connectionId, secretVersion)) is { } cached)
            return cached;

        await using var db = _contexts(tenantId);
        var row = (await ReadRowsAsync(db, connectionId, ct)).FirstOrDefault(r => r.Version == secretVersion)
                  ?? throw new ConnectionSecretNotFoundException(connectionId, secretVersion);
        return await LoadAsync(db, tenantId, connectionId, row, ct);
    }

    /// <summary>
    /// Every credential set a webhook signature may have been made with: the current version first, then any version retired less than 24 h
    /// ago (newest first). Empty when the connection has no secret (or is not this tenant's). Each version is cached as in <see cref="GetAsync"/>.
    /// Plan 4 Task 9 (carried requirement): a version that does not decrypt is skipped (logged at Warning with ids only) and the others are
    /// still returned, so one damaged retired row never blocks verification with the current token.
    /// </summary>
    /// <exception cref="SecretAccessDeniedException">An operator is impersonating (<see cref="ISecretAccessGuard"/>).</exception>
    public async Task<IReadOnlyList<ProviderCredentials>> GetVerificationSetAsync(Guid tenantId, Guid connectionId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant is required.", nameof(tenantId));
        RequireAccess(connectionId);
        await using var db = _contexts(tenantId);
        var result = new List<ProviderCredentials>();
        foreach (var row in await ReadRowsAsync(db, connectionId, ct))
        {
            if (TryGetCached(new CacheKey(tenantId, connectionId, row.Version)) is { } cached)
            {
                result.Add(cached);
                continue;
            }

            try
            {
                result.Add(await LoadAsync(db, tenantId, connectionId, row, ct));
            }
            catch (CryptographicException)
            {
                // LoadAsync logged it (ids only); the remaining versions may still verify the signature.
                LogSkipped(_logger, connectionId, row.Version, tenantId);
            }
        }

        return result;
    }

    /// <summary>The procedure's rows: current first (RetiredAt null), then retired within 24 h, newest first; always inside the tenant in SESSION_CONTEXT.</summary>
    private static async Task<List<SecretRow>> ReadRowsAsync(PlatformDbContext db, Guid connectionId, CancellationToken ct) =>
        await db.Database.SqlQuery<SecretRow>($"EXEC integration.usp_GetProviderConnectionSecret @ConnectionId = {connectionId}").ToListAsync(ct);

    private async Task<ProviderCredentials> LoadAsync(PlatformDbContext db, Guid tenantId, Guid connectionId, SecretRow row, CancellationToken ct)
    {
        string json;
        try
        {
            // Decrypts, then audits Read:Credentials on the connection (on this dp_app context) before returning: fail closed.
            json = await _fields.ReadAsync(db, nameof(ProviderConnection), connectionId, Purposes.ProviderConnectionCredentials, row.Id,
                new EncryptedValue(row.Ciphertext, row.EncryptionKeyId), ct);
        }
        catch (CryptographicException e)
        {
            LogUndecryptable(_logger, connectionId, row.Version, tenantId, e.GetType().Name);
            throw;
        }

        var utf8 = Encoding.UTF8.GetBytes(json);
        var credentials = ProviderCredentials.FromJson(utf8);
        var options = new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = CacheLifetime };
        options.RegisterPostEvictionCallback(static (_, value, _, _) => (value as CachedSecret)?.Clear());
        _cache.Set(new CacheKey(tenantId, connectionId, row.Version), new CachedSecret(utf8), options);
        return credentials;
    }

    private ProviderCredentials? TryGetCached(CacheKey key) =>
        _cache.TryGetValue(key, out var value) && value is CachedSecret entry ? entry.TryMaterialize() : null;

    /// <summary>The cache key: a private type, so no other user of the shared <see cref="IMemoryCache"/> can address these entries.</summary>
    private readonly record struct CacheKey(Guid TenantId, Guid ConnectionId, int Version);

    /// <summary>The cached credential JSON. Zeroed on eviction; a reader racing the eviction sees a miss, never zeroed bytes.</summary>
    private sealed class CachedSecret(byte[] utf8)
    {
        private readonly Lock _gate = new();
        private bool _cleared;

        public ProviderCredentials? TryMaterialize()
        {
            lock (_gate)
                return _cleared ? null : ProviderCredentials.FromJson(utf8);
        }

        public void Clear()
        {
            lock (_gate)
            {
                CryptographicOperations.ZeroMemory(utf8);
                _cleared = true;
            }
        }
    }

    /// <summary>A row of <c>integration.usp_GetProviderConnectionSecret</c>.</summary>
    internal sealed class SecretRow
    {
        public Guid Id { get; set; }
        public int Version { get; set; }
        public byte[] Ciphertext { get; set; } = [];
        public string EncryptionKeyId { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime? RetiredAt { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret version {SecretVersion} of connection {ConnectionId} (tenant {TenantId}) skipped for webhook verification: it does not decrypt.")]
    private static partial void LogSkipped(ILogger logger, Guid connectionId, int secretVersion, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret read for connection {ConnectionId} refused: an operator is impersonating.")]
    private static partial void LogRefused(ILogger logger, Guid connectionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Secret version {SecretVersion} of connection {ConnectionId} (tenant {TenantId}) could not be decrypted ({Error}).")]
    private static partial void LogUndecryptable(ILogger logger, Guid connectionId, int secretVersion, Guid tenantId, string error);
}
