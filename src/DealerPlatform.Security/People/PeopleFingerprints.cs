using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Security.People;

/// <summary>
/// The fingerprint of a dealership person's email address (people data encryption, spec E2): HMAC-SHA256 of the normalised address
/// (<see cref="Normalize"/>) under the dealership's fingerprint key, stored in <c>platform.User.EmailFingerprint</c> (<c>binary(32)</c>,
/// unique per dealership), so the database still refuses two people with one address although the address itself is encrypted.
/// <para>
/// The key: 32 random bytes per dealership, created on first use by <see cref="OfAsync"/>, stored only wrapped by the key-encryption key in
/// <c>platform.TenantFingerprintKey</c> under <c>new DataKeyContext("tenant-fingerprint:{tenantId:N}", keyId)</c>, so a wrapped key copied to
/// another dealership does not unwrap. One key per dealership, enforced by a unique index: two concurrent first uses both try to insert,
/// exactly one wins and the loser reads the winner back (two keys would silently end uniqueness). Fingerprints do not rotate with data keys.
/// </para>
/// <para>
/// Caching: the unwrapped key is cached in this process for <see cref="DataKeyStore.CacheLifetime"/> and zeroed when it expires or the
/// instance is disposed. Only a successful unwrap is cached: a <see cref="KeyEncryptionUnavailableException"/> (key-encryption key
/// unreachable) or a <see cref="CryptographicException"/> (wrapped key not authentic here) propagates and the next call asks again.
/// </para>
/// Each database operation uses its own short-lived context from <c>contexts</c> (own connection, scoped to the dealership: row-level
/// security applies), independent of any caller transaction. Register as a singleton: it holds the cache.
/// </summary>
public sealed class PeopleFingerprints : IDisposable
{
    /// <summary>Length of a fingerprint and of a fingerprint key, in bytes.</summary>
    public const int Size = 32;

    private const int MaxAttempts = 4;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private readonly Func<Guid, PlatformDbContext> _contexts;
    private readonly IKeyEncryptionKeyProvider _kek;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<Guid, CachedKey> _keys = new();

    // Set by Dispose (final review A m1): a load or creation that finishes afterwards zeroes its key and caches nothing.
    private volatile bool _disposed;

    /// <param name="contexts">Creates a context scoped to the given dealership (row-level security applies); this class disposes each one.</param>
    public PeopleFingerprints(Func<Guid, PlatformDbContext> contexts, IKeyEncryptionKeyProvider kek, TimeProvider? clock = null)
    {
        _contexts = contexts ?? throw new ArgumentNullException(nameof(contexts));
        _kek = kek ?? throw new ArgumentNullException(nameof(kek));
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// The one place the address normalisation is written (Decision D2): <see cref="string.Trim()"/>, then Unicode normalisation form C, then
    /// <see cref="string.ToUpperInvariant"/>. The fingerprint is HMAC-SHA256 of the UTF-8 bytes of the result.
    /// <para>
    /// Since people data encryption Task 7 (rollout step (c)) the fingerprint alone decides; the index below was dropped then.
    /// Before it, "the same address" had two layers (recorded pair by pair in <c>AddressIndexVectors</c>): the unique index
    /// <c>IX_User_TenantId_Email</c>, which compares under <c>SQL_Latin1_General_CP1_CI_AS</c>, and the application's lookup (until people
    /// data encryption Task 3: the trimmed address upper-cased with <see cref="string.ToUpperInvariant"/>, compared with SQL's <c>UPPER</c> of
    /// the stored one under the same collation). The two layers do not agree with each other everywhere either: the lookup called a dotless i
    /// and i the same (SQL's UPPER folds the dotless i), the index and this fingerprint call them different.
    /// </para>
    /// <para>
    /// The fingerprint agrees with the index on letter case, a trailing space, a dotted capital I against i, a dotless i against i, a composed
    /// against a decomposed e acute and different local parts. It differs on these recorded pairs, accepted by name: surrounding spaces (index
    /// different, fingerprint same; harmless, the app trims before saving); full-width against ordinary Latin letters and sharp s against ss
    /// (index same, fingerprint different); micro sign against Greek mu and long s against s (index different, fingerprint same: invariant
    /// upper case folds them); Kelvin sign against K, Ohm sign against Greek capital omega, a CJK compatibility ideograph against its unified
    /// ideograph and Greek ano teleia against middle dot (index different, fingerprint same: form C replaces each singleton; the address rule
    /// refuses these four, so only a path that checks with MailAddress alone could store one).
    /// </para>
    /// </summary>
    /// <exception cref="ArgumentException">The address is empty after trimming, or is not well-formed UTF-16 (a lone surrogate): such an
    /// address has no fingerprint, rather than one shared with other ill-formed addresses.</exception>
    public static string Normalize(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        var trimmed = address.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("An address is required.", nameof(address));
        if (!IsWellFormed(trimmed))
            throw new ArgumentException("The address is not well-formed Unicode.", nameof(address));
        return trimmed.Normalize(NormalizationForm.FormC).ToUpperInvariant();
    }

    /// <summary>The fingerprint (<see cref="Size"/> bytes) of <paramref name="address"/> in the dealership, creating the dealership's fingerprint key on first use.</summary>
    /// <exception cref="ArgumentException">See <see cref="Normalize"/>.</exception>
    public async Task<byte[]> OfAsync(Guid tenantId, string address, CancellationToken ct) =>
        await ComputeAsync(tenantId, address, create: true, ct)
        ?? throw new InvalidOperationException("Could not obtain or create the dealership's fingerprint key.");

    /// <summary>
    /// The fingerprint of <paramref name="address"/>, or null when the dealership has no fingerprint key yet (then no person of it has a
    /// fingerprint). Never creates a key: a lookup (and an invitation's acceptance) writes nothing, so it also works where writes are refused
    /// (staff "view as").
    /// </summary>
    /// <exception cref="ArgumentException">See <see cref="Normalize"/>.</exception>
    public Task<byte[]?> TryOfAsync(Guid tenantId, string address, CancellationToken ct) => ComputeAsync(tenantId, address, create: false, ct);

    public void Dispose()
    {
        _disposed = true;
        foreach (var key in _keys.Values)
            key.Dispose();
        _keys.Clear();
    }

    /// <summary>The context a dealership's fingerprint key is wrapped for.</summary>
    public static DataKeyContext KeyContext(Guid tenantId, string keyId) => new($"tenant-fingerprint:{tenantId:N}", keyId);

    private async Task<byte[]?> ComputeAsync(Guid tenantId, string address, bool create, CancellationToken ct)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("A tenant id is required.", nameof(tenantId));
        var data = StrictUtf8.GetBytes(Normalize(address));
        try
        {
            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                var key = TryGetCached(tenantId) ?? await LoadAsync(tenantId, create, ct);
                if (key is null)
                    return null;
                if (key.TryUse(data, out var fingerprint))
                    return fingerprint;
                _keys.TryRemove(new KeyValuePair<Guid, CachedKey>(tenantId, key)); // zeroed between lookup and use: load again
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }

        throw new InvalidOperationException("Could not obtain the dealership's fingerprint key.");
    }

    private CachedKey? TryGetCached(Guid tenantId)
    {
        if (!_keys.TryGetValue(tenantId, out var key))
            return null;
        if (key.Expires > _clock.GetUtcNow())
            return key;
        if (_keys.TryRemove(new KeyValuePair<Guid, CachedKey>(tenantId, key)))
            key.Dispose();
        return null;
    }

    /// <summary>Reads (and unwraps) the dealership's key; with <paramref name="create"/>, creates it when there is none. Null only without <paramref name="create"/>.</summary>
    private async Task<CachedKey?> LoadAsync(Guid tenantId, bool create, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            TenantFingerprintKey? row;
            await using (var db = _contexts(tenantId))
            {
                row = await db.Set<TenantFingerprintKey>().AsNoTracking().Where(k => k.TenantId == tenantId).FirstOrDefaultAsync(ct);
            }

            if (row is not null)
                return Put(tenantId, _kek.Unwrap(row.KekId, row.WrappedKey, KeyContext(tenantId, row.KeyId)));
            if (!create)
                return null;
            if (await TryCreateAsync(tenantId, ct) is { } created)
                return created;
            // Lost the creation race: read the winner back.
        }

        throw new InvalidOperationException("Could not obtain or create the dealership's fingerprint key.");
    }

    /// <summary>
    /// Inserts the dealership's key; null when another caller created it first (the unique index refuses the insert, or the key row and a
    /// person fingerprinted with it appeared after this caller read "no key"). Final review A m3: the rule "never a new
    /// fingerprint key for a dealership whose people have fingerprints" is kept here, in the creator, not only in the lookup that callers are
    /// expected to make first: a second key would make every existing address look free. Before rollout step (c) a dealership may have people
    /// without fingerprints (the backfill then creates the first key), so the test is "a person with a fingerprint", in plain SQL (the model
    /// calls the column required).
    /// </summary>
    /// <exception cref="CryptographicException">The dealership has people with fingerprints (its key row was lost).</exception>
    private async Task<CachedKey?> TryCreateAsync(Guid tenantId, CancellationToken ct)
    {
        var key = RandomNumberGenerator.GetBytes(Size);
        var keep = false;
        try
        {
            await using var db = _contexts(tenantId);
            var fingerprinted = await db.Database.SqlQuery<int>(
                    $"SELECT CASE WHEN EXISTS (SELECT 1 FROM platform.[User] WHERE TenantId = {tenantId} AND EmailFingerprint IS NOT NULL) THEN 1 ELSE 0 END AS [Value]")
                .SingleAsync(ct);
            if (fingerprinted == 1)
            {
                // A person's fingerprint is computed from a committed key, so a fingerprinted person means a key row was committed before
                // them. If this caller read "no key" before another caller created it (two people added at once to a dealership with no
                // key), that row is visible now: read it back, as after a lost insert. Read in this order (people, then key) on purpose.
                if (await db.Set<TenantFingerprintKey>().AsNoTracking().AnyAsync(k => k.TenantId == tenantId, ct))
                    return null;
                throw new CryptographicException("The dealership's fingerprint key is missing.");
            }
            var now = _clock.GetUtcNow().UtcDateTime;
            var keyId = $"fpk-{now:yyyyMMddHHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant()}";
            var wrapped = _kek.Wrap(key, KeyContext(tenantId, keyId));
            db.Add(new TenantFingerprintKey { TenantId = tenantId, KeyId = keyId, WrappedKey = wrapped.WrappedKey, KekId = wrapped.KekId, ActivatedAt = now });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
            {
                return null;
            }

            keep = true;
            return Put(tenantId, key);
        }
        finally
        {
            if (!keep)
                CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Caches <paramref name="key"/> (taking ownership). If another thread cached the dealership's key first, ours is zeroed and theirs returned.</summary>
    /// <exception cref="ObjectDisposedException">This instance was disposed (a load that outlived it): the key is zeroed, nothing is cached.</exception>
    private CachedKey Put(Guid tenantId, byte[] key)
    {
        if (_disposed)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new ObjectDisposedException(nameof(PeopleFingerprints));
        }

        Sweep();
        var entry = new CachedKey(key, _clock.GetUtcNow() + DataKeyStore.CacheLifetime);
        var stored = _keys.GetOrAdd(tenantId, entry);
        if (!ReferenceEquals(stored, entry))
            entry.Dispose();
        if (_disposed)
        {
            // Disposed while this was being added (final review A m1): zero the entry whether or not Dispose saw it.
            _keys.TryRemove(new KeyValuePair<Guid, CachedKey>(tenantId, stored));
            stored.Dispose();
            throw new ObjectDisposedException(nameof(PeopleFingerprints));
        }

        return stored;
    }

    private void Sweep()
    {
        var now = _clock.GetUtcNow();
        foreach (var (id, key) in _keys)
            if (key.Expires <= now && _keys.TryRemove(new KeyValuePair<Guid, CachedKey>(id, key)))
                key.Dispose();
    }

    private static bool IsWellFormed(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(s[i]))
            {
                return false;
            }
        }

        return true;
    }

    private sealed class CachedKey(byte[] key, DateTimeOffset expires)
    {
        private readonly ReaderWriterLockSlim _gate = new();
        private bool _disposed;

        public DateTimeOffset Expires { get; } = expires;

        public bool TryUse(byte[] data, out byte[] fingerprint)
        {
            _gate.EnterReadLock();
            try
            {
                if (_disposed)
                {
                    fingerprint = [];
                    return false;
                }

                fingerprint = HMACSHA256.HashData(key, data);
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
                CryptographicOperations.ZeroMemory(key);
            }
            finally
            {
                _gate.ExitWriteLock();
            }
        }
    }
}
