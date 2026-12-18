using System.Data.SqlTypes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Security.People;

/// <summary>
/// The one reader that decrypts a dealership person's name and address (people data encryption, spec E3). Every method works on the
/// <see cref="PlatformDbContext"/> it is given, and the dealership is that context's <c>Tenant.TenantId</c> (required). Register as a singleton.
/// <para>
/// Reading rule (rollout step (c), Task 7): both values are decrypted under the row's <c>EncryptionKeyId</c>, bound to the dealership, the
/// column and the person's id. The plain <c>Email</c> and <c>DisplayName</c> columns are never read (rollout step (d), Task 8, dropped them). A row with an empty key id or an empty
/// ciphertext is unreadable.
/// </para>
/// <para>
/// Degradation: a value that does not decrypt (<see cref="CryptographicException"/>: unknown key id, altered bytes, another dealership's or
/// another person's ciphertext) makes that one person <see cref="Person.Readable"/> false with <see cref="UnavailableName"/> and an empty
/// address; the others are returned and one error is logged per call with the dealership id, the count and the person ids (never a value).
/// A data key that does not work at all (<see cref="DataKeyUnusableException"/>) is tried once per call: later rows under it are unreadable
/// without another key-store round trip.
/// A <see cref="KeyEncryptionUnavailableException"/> is never caught here: it propagates (the API answers 503) and nothing is cached.
/// </para>
/// <para>
/// Caching: <see cref="Person"/> results and the <see cref="AllAsync"/> list are cached per context instance (one request in the API, one job
/// in the Workers), so a second read in the same context does not query again. Misses are not cached, and <see cref="FindByAddressAsync"/>
/// is never cached: People writes check the address again under the dealership's People lock, and that check must see the database.
/// <see cref="Forget"/> drops a person after a change.
/// </para>
/// </summary>
public sealed partial class PeopleDirectory(IFieldEncryptor encryptor, PeopleFingerprints fingerprints, ILogger<PeopleDirectory> log)
{
    /// <summary>The name shown for a person whose stored values do not decrypt.</summary>
    public const string UnavailableName = "Name unavailable";

    private readonly ConditionalWeakTable<PlatformDbContext, Cache> _caches = new();

    /// <summary>
    /// Name order of people lists: invariant culture ignoring case, then ordinal (so names differing only in case keep one stable order),
    /// then the id as SQL Server orders a <c>uniqueidentifier</c> (as the <c>ORDER BY DisplayName, Id</c> queries did).
    /// </summary>
    public static IComparer<Person> NameOrder { get; } = Comparer<Person>.Create((a, b) =>
    {
        var byName = StringComparer.InvariantCultureIgnoreCase.Compare(a.DisplayName, b.DisplayName);
        if (byName != 0) return byName;
        byName = string.CompareOrdinal(a.DisplayName, b.DisplayName);
        return byName != 0 ? byName : new SqlGuid(a.Id).CompareTo(new SqlGuid(b.Id));
    });

    /// <summary>The person's name (<see cref="UnavailableName"/> when unreadable), or null when the dealership has no such person.</summary>
    public async Task<string?> NameOfAsync(PlatformDbContext db, Guid userId, CancellationToken ct) =>
        (await PersonOfAsync(db, userId, ct))?.DisplayName;

    /// <summary>The names of those of <paramref name="userIds"/> that are people of the dealership (absent ids are left out).</summary>
    public async Task<IReadOnlyDictionary<Guid, string>> NamesOfAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var tenantId = TenantOf(db);
        var cache = _caches.GetOrCreateValue(db);
        var missing = userIds.Distinct().Where(id => !cache.People.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var rows = await Rows(db.Set<User>().Where(u => u.TenantId == tenantId && missing.Contains(u.Id))).ToListAsync(ct);
            foreach (var person in await DecodeAsync(tenantId, rows, ct))
                cache.People[person.Id] = person;
        }

        var names = new Dictionary<Guid, string>();
        foreach (var id in userIds)
            if (cache.People.TryGetValue(id, out var person))
                names[id] = person.DisplayName;
        return names;
    }

    /// <summary>The person, or null when the dealership has no such person (an unreadable person is returned with <see cref="Person.Readable"/> false).</summary>
    public async Task<Person?> PersonOfAsync(PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        var tenantId = TenantOf(db);
        var cache = _caches.GetOrCreateValue(db);
        if (cache.People.TryGetValue(userId, out var cached))
            return cached;
        var rows = await Rows(db.Set<User>().Where(u => u.TenantId == tenantId && u.Id == userId)).ToListAsync(ct);
        if (rows.Count == 0)
            return null;
        var person = (await DecodeAsync(tenantId, rows, ct))[0];
        cache.People[person.Id] = person;
        return person;
    }

    /// <summary>Every person of the dealership, in <see cref="NameOrder"/>.</summary>
    public async Task<IReadOnlyList<Person>> AllAsync(PlatformDbContext db, CancellationToken ct)
    {
        var tenantId = TenantOf(db);
        var cache = _caches.GetOrCreateValue(db);
        if (cache.All is { } all)
            return all;
        var rows = await Rows(db.Set<User>().Where(u => u.TenantId == tenantId)).ToListAsync(ct);
        var people = await DecodeAsync(tenantId, rows, ct);
        people.Sort(NameOrder);
        foreach (var person in people)
            cache.People[person.Id] = person;
        return cache.All = people.AsReadOnly();
    }

    /// <summary>
    /// The person of the dealership with <paramref name="address"/>, or null: the person whose fingerprint is the address's
    /// (<see cref="PeopleFingerprints.Normalize"/>: case, surrounding spaces and composition do not matter). The lookup never creates a key (it
    /// writes nothing): when the dealership has no fingerprint key it has no person, and the answer is null. Never cached.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="tenantId"/> is not the context's dealership, or the address has no fingerprint
    /// (see <see cref="PeopleFingerprints.Normalize"/>).</exception>
    /// <exception cref="CryptographicException">The dealership's fingerprint key does not unwrap, or the dealership has people but no
    /// fingerprint key (the key row was lost: a new key would make every existing address look free, so the lookup refuses).</exception>
    public async Task<Guid?> FindByAddressAsync(PlatformDbContext db, Guid tenantId, string address, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (TenantOf(db) != tenantId)
            throw new ArgumentException("The dealership is not the context's dealership.", nameof(tenantId));
        var fingerprint = await fingerprints.TryOfAsync(tenantId, address, ct);
        var people = db.Set<User>().AsNoTracking().Where(u => u.TenantId == tenantId);
        if (fingerprint is null)
        {
            if (await people.AnyAsync(ct))
            {
                LogFingerprintKeyMissing(log, tenantId);
                throw new CryptographicException("The dealership's fingerprint key is missing.");
            }

            return null;
        }

        return await people.Where(u => u.EmailFingerprint == fingerprint).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Decrypts a person's stored values handed in as they are stored (people data encryption Task 6: the migrator's backfill and
    /// <c>--verify-people</c> read the table with plain SQL, because they must also upgrade a database the EF model no longer matches). Nothing is
    /// cached and nothing is logged; the caller decides what an unreadable person means.
    /// </summary>
    /// <exception cref="CryptographicException">A value does not decrypt (<see cref="DataKeyUnusableException"/> when the key itself does not work).</exception>
    /// <exception cref="KeyEncryptionUnavailableException">The key-encryption key cannot be reached.</exception>
    public async Task<Person> DecryptStoredAsync(Guid tenantId, Guid userId, byte[] emailEncrypted, byte[] displayNameEncrypted, string keyId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(emailEncrypted);
        ArgumentNullException.ThrowIfNull(displayNameEncrypted);
        if (string.IsNullOrEmpty(keyId))
            throw new CryptographicException("The value could not be decrypted.");
        var email = await encryptor.DecryptAsync(tenantId, Purposes.PersonEmail, userId, new EncryptedValue(emailEncrypted, keyId), ct);
        var name = await encryptor.DecryptAsync(tenantId, Purposes.PersonDisplayName, userId, new EncryptedValue(displayNameEncrypted, keyId), ct);
        return new Person(userId, name, email, true);
    }

    /// <summary>Drops <paramref name="userId"/> (and the cached list) from <paramref name="db"/>'s cache, after a change to the person.</summary>
    public void Forget(PlatformDbContext db, Guid userId)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (!_caches.TryGetValue(db, out var cache))
            return;
        cache.People.Remove(userId);
        cache.All = null;
    }

    private static Guid TenantOf(PlatformDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.Tenant.TenantId is { } id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException("The people directory needs a context bound to a dealership.");
    }

    private static IQueryable<Row> Rows(IQueryable<User> people) =>
        people.AsNoTracking()
            .Select(u => new Row(u.Id, u.EmailEncrypted, u.DisplayNameEncrypted, u.EncryptionKeyId));

    /// <summary>Decodes every row; nothing is cached by the caller unless this returns (a <see cref="KeyEncryptionUnavailableException"/> propagates).</summary>
    private async Task<List<Person>> DecodeAsync(Guid tenantId, List<Row> rows, CancellationToken ct)
    {
        var people = new List<Person>(rows.Count);
        List<Guid>? unreadable = null;
        // Data keys that did not work in this batch: tried once, not once per row (a broken key under 200 people is one key-store round
        // trip, not 200). Per batch only: the next call tries again.
        var unusableKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var person = await DecodeAsync(tenantId, row, unusableKeys, ct);
            if (!person.Readable)
                (unreadable ??= []).Add(person.Id);
            people.Add(person);
        }

        if (unreadable is not null)
            LogUnreadable(log, tenantId, unreadable.Count, string.Join(",", unreadable));
        return people;
    }

    private async Task<Person> DecodeAsync(Guid tenantId, Row row, HashSet<string> unusableKeys, CancellationToken ct)
    {
        if (row.EmailEncrypted.Length == 0 || row.DisplayNameEncrypted.Length == 0 || string.IsNullOrEmpty(row.EncryptionKeyId)
            || unusableKeys.Contains(row.EncryptionKeyId))
            return Unreadable(row.Id);
        try
        {
            var email = await encryptor.DecryptAsync(tenantId, Purposes.PersonEmail, row.Id, new EncryptedValue(row.EmailEncrypted, row.EncryptionKeyId), ct);
            var name = await encryptor.DecryptAsync(tenantId, Purposes.PersonDisplayName, row.Id, new EncryptedValue(row.DisplayNameEncrypted, row.EncryptionKeyId), ct);
            return new Person(row.Id, name, email, true);
        }
        catch (DataKeyUnusableException)
        {
            // The key itself does not work (not this one value): every later row under it in this batch is unreadable too.
            unusableKeys.Add(row.EncryptionKeyId);
            return Unreadable(row.Id);
        }
        catch (CryptographicException)
        {
            return Unreadable(row.Id);
        }
    }

    private static Person Unreadable(Guid id) => new(id, UnavailableName, "", false);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "People of tenant {TenantId}: the dealership has people but no fingerprint key; address lookups are refused until the key row is restored.")]
    private static partial void LogFingerprintKeyMissing(ILogger logger, Guid tenantId);

    [LoggerMessage(Level = LogLevel.Error, Message = "People of tenant {TenantId}: {Count} person(s) could not be decrypted and are shown as unavailable ({PersonIds}).")]
    private static partial void LogUnreadable(ILogger logger, Guid tenantId, int count, string personIds);

    private sealed record Row(Guid Id, byte[] EmailEncrypted, byte[] DisplayNameEncrypted, string EncryptionKeyId);

    private sealed class Cache
    {
        public Dictionary<Guid, Person> People { get; } = [];
        public IReadOnlyList<Person>? All { get; set; }
    }
}
