using System.Collections.Concurrent;
using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Security.Encryption;

/// <summary>Runs with an unwrapped data key. The span is valid only for the duration of the call: copy nothing out of it.</summary>
public delegate T KeyOperation<out T>(string keyId, ReadOnlySpan<byte> dek);

/// <summary>
/// Creates, finds, unwraps and rotates per-tenant data keys (platform.TenantDataKey). Register as a singleton: it holds the cache.
/// <para>
/// Keys are created on first use. Two concurrent first uses for one tenant both try to insert; the filtered unique index
/// (one active key per tenant) lets exactly one win, and the loser reads the winner back.
/// </para>
/// <para>
/// Caching: unwrapped keys are cached in this process, per (tenant, key id), for <see cref="CacheLifetime"/>; the tenant's active
/// key id is cached for the same window and dropped on a local <see cref="RotateAsync"/>. A rotation made by another process is
/// therefore picked up within ten minutes, and until then this process keeps encrypting under the just-retired key, which stays
/// valid for decryption. Expired or replaced entries are zeroed, and so is a key whose shared load finishes after <see cref="Dispose"/>. A key is only ever handed out through <see cref="KeyOperation{T}"/>,
/// under a read lock that eviction takes exclusively, so key bytes are never zeroed while in use.
/// </para>
/// <para>Each operation uses its own short-lived, tenant-scoped context (own connection), independent of any caller transaction.</para>
/// <para>
/// KEK failures: only a successful unwrap is cached. A <see cref="CryptographicException"/> from the KEK (unknown KEK, not
/// authentic) and a <see cref="KeyEncryptionUnavailableException"/> (KMS unreachable, throttled, refused) both propagate to the
/// caller and leave the cache untouched: an outage is never remembered as a bad key. Callers that need the same key at the same moment
/// share one load (single flight: per tenant and key id for a key, per tenant for the active key, including its first creation), so N
/// simultaneous readers of a cold key make one KEK call between them, whether it succeeds or fails; a caller that is cancelled stops
/// waiting, and the shared load goes on for the others. An unreachable KEK is then remembered for <see cref="UnavailableWindow"/> only
/// (people data encryption, Task 5), per key-encryption key id (final review A I1: the KEK version that wrapped the key being unwrapped;
/// one fixed entry for wraps, which always use the current version), so one refused version (a disabled one answers 403, which the provider
/// reports as unavailable) never makes the dealerships whose keys another version wrapped fail. Within that window every later call that
/// would need that KEK id fails fast with a new <see cref="KeyEncryptionUnavailableException"/> instead of asking it again. After the window
/// (final review A I2) exactly one caller asks the KEK again while the failure is remembered; every other caller needing that KEK id fails
/// fast until that probe returns, so a long outage costs one blocked thread per KEK id, not one per dealership with a cold key (the probe is
/// bounded only by the provider's network timeout and retries: one that never returned would keep that KEK id failing fast until restart). A success
/// forgets the failure. Cached keys keep working meanwhile. A data key that does not work (<see cref="DataKeyUnusableException"/>: a key id
/// the tenant does not own, a wrapped key the KEK refuses) is remembered per (tenant, key id) for the same window (final review A m4), so a
/// page of a dealership with a broken key costs one key-store round trip per window, not one per request. A key id this
/// tenant does not own, or a wrapped key the KEK refuses as not authentic, surfaces as <see cref="DataKeyUnusableException"/> (a
/// <see cref="CryptographicException"/>), so a caller can tell a key that does not work from one altered value.
/// </para>
/// </summary>
public sealed class DataKeyStore : IDisposable
{
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long a <see cref="KeyEncryptionUnavailableException"/> from the KEK is remembered before the KEK is asked again.</summary>
    public static readonly TimeSpan UnavailableWindow = TimeSpan.FromSeconds(10);
    private const int DataKeySize = 32;
    private const int MaxAttempts = 4;

    private readonly Func<Guid, PlatformDbContext> _contexts;
    private readonly IKeyEncryptionKeyProvider _kek;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(Guid Tenant, string KeyId), CachedKey> _keys = new();
    private readonly ConcurrentDictionary<Guid, ActivePointer> _active = new();
    private readonly ConcurrentDictionary<(Guid Tenant, string KeyId), Lazy<Task<CachedKey>>> _loads = new();
    private readonly ConcurrentDictionary<Guid, Lazy<Task<CachedKey>>> _activeLoads = new();
    private int _waiting;

    // Set by Dispose (Task 6 review m3): a shared load that finishes afterwards zeroes its key and caches nothing.
    private volatile bool _disposed;

    // Per key-encryption key id ("" for wraps): when the KEK was last found unreachable, and whether a caller is probing it again.
    private readonly ConcurrentDictionary<string, KekGate> _kekGates = new(StringComparer.Ordinal);

    // Final review A m4: (tenant, key id) found unusable, until when (UTC ticks).
    private readonly ConcurrentDictionary<(Guid Tenant, string KeyId), long> _unusable = new();

    /// <summary>The fixed <see cref="_kekGates"/> entry of wraps (they always use the KEK's current version).</summary>
    private const string WrapGate = "";

    /// <param name="contexts">Creates a context scoped to the given tenant (RLS applies); the store disposes each one.</param>
    public DataKeyStore(Func<Guid, PlatformDbContext> contexts, IKeyEncryptionKeyProvider kek, TimeProvider? clock = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _kek = kek ?? throw new ArgumentNullException(nameof(kek));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Runs <paramref name="operation"/> with the tenant's active key, creating the first key on first use.</summary>
    public async Task<T> UseActiveKeyAsync<T>(Guid tenantId, KeyOperation<T> operation, CancellationToken ct)
    {
        EnsureTenant(tenantId);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var key = TryGetCachedActive(tenantId) ?? await LoadOrCreateActiveAsync(tenantId, ct);
            if (key.TryUse(operation, out var result))
                return result;
            // Evicted between lookup and use; reload.
            _active.TryRemove(tenantId, out _);
        }

        throw new InvalidOperationException("Could not obtain the tenant's active data key.");
    }

    /// <summary>Runs <paramref name="operation"/> with a specific (possibly retired) key. A key id this tenant does not own throws <see cref="CryptographicException"/>.</summary>
    public async Task<T> UseKeyAsync<T>(Guid tenantId, string keyId, KeyOperation<T> operation, CancellationToken ct)
    {
        EnsureTenant(tenantId);
        ArgumentNullException.ThrowIfNull(keyId);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var key = TryGetCached(tenantId, keyId) ?? await LoadAsync(tenantId, keyId, ct);
            if (key.TryUse(operation, out var result))
                return result;
            // Final review A m2: the entry was disposed under us; remove that entry only (another thread may have cached a fresh one).
            _keys.TryRemove(new KeyValuePair<(Guid, string), CachedKey>((tenantId, keyId), key));
        }

        throw new InvalidOperationException("Could not obtain the data key.");
    }

    /// <summary>
    /// Retires the active key and activates a new one in one transaction; old ciphertext still decrypts by key id. Returns the
    /// new active key id. If another caller rotated first, that caller's key is returned and nothing further is rotated.
    /// </summary>
    public async Task<string> RotateAsync(Guid tenantId, CancellationToken ct)
    {
        EnsureTenant(tenantId);
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var dek = RandomNumberGenerator.GetBytes(DataKeySize);
            var keep = false;
            try
            {
                await using var db = _contexts(tenantId);
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var current = await db.Set<TenantDataKey>().AsNoTracking()
                    .Where(k => k.TenantId == tenantId && k.RetiredAt == null)
                    .Select(k => k.KeyId).FirstOrDefaultAsync(ct);
                if (current is not null)
                {
                    try
                    {
                        await db.Database.ExecuteSqlInterpolatedAsync($"EXEC platform.usp_RetireDataKey @KeyId = {current}", ct);
                    }
                    catch (SqlException e) when (e.Number == 50051)
                    {
                        // Retired concurrently by another rotation: theirs counts.
                        _active.TryRemove(tenantId, out _);
                        return (await LoadOrCreateActiveAsync(tenantId, ct)).KeyId;
                    }
                }

                var row = NewRow(tenantId, dek);
                db.Add(row);
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateException e) when (IsUniqueViolation(e))
                {
                    continue; // another caller activated a key meanwhile: roll back and re-read
                }

                await tx.CommitAsync(ct);
                keep = true;
                _active.TryRemove(tenantId, out _);
                return Put(tenantId, row.KeyId, dek).KeyId; // Put takes ownership of dek
            }
            finally
            {
                if (!keep)
                    CryptographicOperations.ZeroMemory(dek);
            }
        }

        throw new InvalidOperationException("Could not rotate the tenant's data key.");
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var key in _keys.Values)
            key.Dispose();
        _keys.Clear();
        _active.Clear();
    }

    private static void EnsureTenant(Guid tenantId)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
    }

    private CachedKey? TryGetCachedActive(Guid tenantId)
    {
        if (!_active.TryGetValue(tenantId, out var pointer))
            return null;
        if (pointer.Expires <= _clock.GetUtcNow())
        {
            _active.TryRemove(tenantId, out _);
            return null;
        }

        return TryGetCached(tenantId, pointer.KeyId);
    }

    private CachedKey? TryGetCached(Guid tenantId, string keyId)
    {
        if (!_keys.TryGetValue((tenantId, keyId), out var key))
            return null;
        if (key.Expires <= _clock.GetUtcNow())
        {
            if (_keys.TryRemove(new KeyValuePair<(Guid, string), CachedKey>((tenantId, keyId), key)))
                key.Dispose();
            return null;
        }

        return key;
    }

    /// <summary>Caches <paramref name="dek"/> (taking ownership). If another thread cached the same key first, ours is zeroed and theirs returned.</summary>
    /// <exception cref="ObjectDisposedException">The store was disposed (a shared load that outlived it): the key is zeroed, nothing is cached.</exception>
    private CachedKey Put(Guid tenantId, string keyId, byte[] dek)
    {
        if (_disposed)
        {
            CryptographicOperations.ZeroMemory(dek);
            throw new ObjectDisposedException(nameof(DataKeyStore));
        }

        Sweep();
        var entry = new CachedKey(keyId, dek, _clock.GetUtcNow() + CacheLifetime);
        var stored = _keys.GetOrAdd((tenantId, keyId), entry);
        if (!ReferenceEquals(stored, entry))
            entry.Dispose();
        if (_disposed)
        {
            // Disposed while this was being added: Dispose may have cleared the table before the add. Final review A m1: zero the entry
            // whether or not it is still in the table (Dispose is idempotent).
            _keys.TryRemove(new KeyValuePair<(Guid, string), CachedKey>((tenantId, keyId), stored));
            stored.Dispose();
            throw new ObjectDisposedException(nameof(DataKeyStore));
        }

        return stored;
    }

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (id, key) in _keys)
            if (key.Expires <= now && _keys.TryRemove(new KeyValuePair<(Guid, string), CachedKey>(id, key)))
                key.Dispose();
    }

    /// <summary>How many callers are waiting for a shared load right now (tests: every caller of a burst has joined).</summary>
    internal int Waiting => Volatile.Read(ref _waiting);

    /// <summary>
    /// Single flight: the load of <paramref name="key"/> already under way, or a new one; the caller waits for it until
    /// <paramref name="ct"/> (the load itself is not cancelled by one caller, so the others still get it). The load leaves the table when it
    /// ends, so a failure is not shared with callers that come afterwards (the KEK window decides for them).
    /// </summary>
    private async Task<CachedKey> SharedAsync<TKey>(ConcurrentDictionary<TKey, Lazy<Task<CachedKey>>> loads, TKey key, Func<Task<CachedKey>> load,
        CancellationToken ct) where TKey : notnull
    {
        Lazy<Task<CachedKey>>? mine = null;
        mine = new Lazy<Task<CachedKey>>(() => RunAsync());
        var flight = loads.GetOrAdd(key, mine);
        Interlocked.Increment(ref _waiting);
        try
        {
            return await flight.Value.WaitAsync(ct);
        }
        finally
        {
            Interlocked.Decrement(ref _waiting);
        }

        async Task<CachedKey> RunAsync()
        {
            try
            {
                await Task.Yield(); // never run the load on the first caller's stack inside Lazy.Value
                return await load();
            }
            finally
            {
                loads.TryRemove(new KeyValuePair<TKey, Lazy<Task<CachedKey>>>(key, mine!));
            }
        }
    }

    private Task<CachedKey> LoadAsync(Guid tenantId, string keyId, CancellationToken ct)
    {
        if (_unusable.TryGetValue((tenantId, keyId), out var until))
        {
            if (_clock.GetUtcNow().UtcTicks < until)
                throw new DataKeyUnusableException();
            _unusable.TryRemove(new KeyValuePair<(Guid, string), long>((tenantId, keyId), until));
        }

        return SharedAsync(_loads, (tenantId, keyId), () => LoadCoreAsync(tenantId, keyId), ct);
    }

    /// <summary>Final review A m4: remembers that (tenant, key id) does not work, for <see cref="UnavailableWindow"/>; expired entries are dropped.</summary>
    private void RememberUnusable(Guid tenantId, string keyId)
    {
        var now = _clock.GetUtcNow().UtcTicks;
        foreach (var (id, until) in _unusable)
            if (until <= now)
                _unusable.TryRemove(new KeyValuePair<(Guid, string), long>(id, until));
        _unusable[(tenantId, keyId)] = now + UnavailableWindow.Ticks;
    }

    private async Task<CachedKey> LoadCoreAsync(Guid tenantId, string keyId)
    {
        var ct = CancellationToken.None; // shared by every waiter: one caller's cancellation does not end it
        await using var db = _contexts(tenantId);
        var row = await db.Set<TenantDataKey>().AsNoTracking()
            .Where(k => k.TenantId == tenantId && k.KeyId == keyId)
            .Select(k => new { k.WrappedKey, k.KekId })
            .FirstOrDefaultAsync(ct);
        // Unknown to this tenant (another tenant's key id, or a made-up one): to a caller, indistinguishable from a bad ciphertext.
        if (row is null)
        {
            RememberUnusable(tenantId, keyId);
            throw new DataKeyUnusableException();
        }

        byte[] dek;
        try
        {
            dek = Kek(row.KekId, () => _kek.Unwrap(row.KekId, row.WrappedKey, DataKeyContext.ForTenant(tenantId, keyId)));
        }
        catch (CryptographicException e) when (e is not DataKeyUnusableException)
        {
            RememberUnusable(tenantId, keyId);
            throw new DataKeyUnusableException(e);
        }
        return Put(tenantId, keyId, dek);
    }

    private Task<CachedKey> LoadOrCreateActiveAsync(Guid tenantId, CancellationToken ct) =>
        SharedAsync(_activeLoads, tenantId, () => LoadOrCreateActiveCoreAsync(tenantId), ct);

    private async Task<CachedKey> LoadOrCreateActiveCoreAsync(Guid tenantId)
    {
        var ct = CancellationToken.None; // shared by every waiter
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            string? activeId;
            await using (var db = _contexts(tenantId))
            {
                activeId = await db.Set<TenantDataKey>().AsNoTracking()
                    .Where(k => k.TenantId == tenantId && k.RetiredAt == null)
                    .Select(k => k.KeyId).FirstOrDefaultAsync(ct);
            }

            var key = activeId is null ? await TryCreateAsync(tenantId, ct) : TryGetCached(tenantId, activeId) ?? await LoadAsync(tenantId, activeId, ct);
            if (key is not null)
            {
                _active[tenantId] = new ActivePointer(key.KeyId, key.Expires);
                return key;
            }
            // Lost the creation race (or the active key changed under us): read back.
        }

        throw new InvalidOperationException("Could not obtain or create the tenant's active data key.");
    }

    /// <summary>Inserts a new active key; null when the unique index says one already exists (a concurrent first use won).</summary>
    private async Task<CachedKey?> TryCreateAsync(Guid tenantId, CancellationToken ct)
    {
        var dek = RandomNumberGenerator.GetBytes(DataKeySize);
        var keep = false;
        try
        {
            var row = NewRow(tenantId, dek);
            await using var db = _contexts(tenantId);
            db.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (IsUniqueViolation(e))
            {
                return null;
            }

            keep = true;
            return Put(tenantId, row.KeyId, dek);
        }
        finally
        {
            if (!keep)
                CryptographicOperations.ZeroMemory(dek);
        }
    }

    private TenantDataKey NewRow(Guid tenantId, byte[] dek)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var keyId = $"dek-{now:yyyyMMddHHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}";
        // The KEK id comes back with the wrap: under a KEK rotation it is the version that actually wrapped this key.
        var wrapped = Kek(WrapGate, () => _kek.Wrap(dek, DataKeyContext.ForTenant(tenantId, keyId)));
        return new TenantDataKey
        {
            TenantId = tenantId,
            KeyId = keyId,
            WrappedKey = wrapped.WrappedKey,
            KekId = wrapped.KekId,
            ActivatedAt = now,
        };
    }

    /// <summary>
    /// Calls the KEK for <paramref name="kekId"/> (final review A I1: one window per KEK id) unless that id was found unreachable less than
    /// <see cref="UnavailableWindow"/> ago (then fails fast with the same exception type). Once the window is over and the failure is still
    /// remembered, exactly one caller asks again (final review A I2); the others fail fast until it returns. A
    /// <see cref="KeyEncryptionUnavailableException"/> from the KEK starts a new window; any other outcome (the KEK answered) forgets the failure.
    /// </summary>
    private T Kek<T>(string kekId, Func<T> call)
    {
        var gate = _kekGates.GetOrAdd(kekId, _ => new KekGate());
        var remembered = Interlocked.Read(ref gate.UnavailableUntil);
        var probing = false;
        if (remembered != 0)
        {
            if (_clock.GetUtcNow().UtcTicks < remembered)
                throw new KeyEncryptionUnavailableException("The key-encryption key was unreachable moments ago; not asked again yet.");
            if (Interlocked.CompareExchange(ref gate.Probing, 1, 0) != 0)
                throw new KeyEncryptionUnavailableException("The key-encryption key was unreachable moments ago; it is being asked again.");
            probing = true;
        }

        try
        {
            var result = call();
            Interlocked.Exchange(ref gate.UnavailableUntil, 0);
            return result;
        }
        catch (KeyEncryptionUnavailableException)
        {
            Interlocked.Exchange(ref gate.UnavailableUntil, (_clock.GetUtcNow() + UnavailableWindow).UtcTicks);
            throw;
        }
        catch (CryptographicException)
        {
            Interlocked.Exchange(ref gate.UnavailableUntil, 0); // the KEK answered: it is reachable
            throw;
        }
        finally
        {
            if (probing)
                Volatile.Write(ref gate.Probing, 0);
        }
    }

    /// <summary>One key-encryption key id's outage memory: UTC ticks until which it counts as unreachable (0: none), and the probe flag.</summary>
    private sealed class KekGate
    {
        public long UnavailableUntil;
        public int Probing;
    }

    private static bool IsUniqueViolation(DbUpdateException e) => e.InnerException is SqlException { Number: 2601 or 2627 };

    private sealed record ActivePointer(string KeyId, DateTimeOffset Expires);

    private sealed class CachedKey(string keyId, byte[] dek, DateTimeOffset expires)
    {
        private readonly ReaderWriterLockSlim _gate = new();
        private bool _disposed;

        public string KeyId { get; } = keyId;
        public DateTimeOffset Expires { get; } = expires;

        public bool TryUse<T>(KeyOperation<T> operation, out T result)
        {
            _gate.EnterReadLock();
            try
            {
                if (_disposed)
                {
                    result = default!;
                    return false;
                }

                result = operation(KeyId, dek);
                return true;
            }
            finally
            {
                _gate.ExitReadLock();
            }
        }

        public void Dispose()
        {
            _gate.EnterWriteLock();
            try
            {
                if (_disposed) return;
                _disposed = true;
                CryptographicOperations.ZeroMemory(dek);
            }
            finally
            {
                _gate.ExitWriteLock();
            }
        }
    }
}

/// <summary>
/// People data encryption, Task 4: the data key itself cannot be used (a key id the tenant does not own, or a wrapped key the KEK refuses
/// as not authentic), as opposed to one value that does not decrypt under a good key. A <see cref="CryptographicException"/>, so every
/// existing catch still applies; a reader of many rows under one key id (<c>PeopleDirectory</c>) uses it to try that key once per batch.
/// Says nothing of the key or the value.
/// </summary>
public sealed class DataKeyUnusableException : CryptographicException
{
    public DataKeyUnusableException() : base("The value could not be decrypted.") { }

    public DataKeyUnusableException(Exception innerException) : base("The value could not be decrypted.", innerException) { }
}
