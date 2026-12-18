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
/// address; the others are returned and an error is logged with the dealership id, the count and the person ids (never a value): once per
/// dealership, kind of read and set of unreadable people per <see cref="UnreadableLogInterval"/> in a process (final review C M3, A m4), so
/// one damaged row read by every client on every presence change does not write a line each time.
/// A data key that does not work at all (<see cref="DataKeyUnusableException"/>) is tried once per call: later rows under it are unreadable
/// without another key-store round trip.
/// A <see cref="KeyEncryptionUnavailableException"/> is never caught here: it propagates (the API answers 503) and nothing is cached.
/// </para>
/// <para>
/// Names only (final review C M2): <see cref="NamesOfAsync"/>, <see cref="NameOfAsync"/> and <see cref="AllNamesAsync"/> read and decrypt the
/// name alone. A person whose address alone is damaged keeps their name there; the address is never decrypted for a list of names.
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

    /// <summary>How long a process keeps quiet about the same unreadable people of a dealership after logging them (final review C M3).</summary>
    public static readonly TimeSpan UnreadableLogInterval = TimeSpan.FromMinutes(10);

    // (dealership, names only) -> the signature of the last unreadable set logged, and until when (Environment.TickCount64) it is not logged again.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Tenant, bool NamesOnly), (int Signature, long Until)> _unreadableLogged = new();

    /// <summary>
    /// Name order of people lists: invariant culture ignoring case, then ordinal (so names differing only in case keep one stable order),
    /// then the id as SQL Server orders a <c>uniqueidentifier</c> (as the <c>ORDER BY DisplayName, Id</c> queries did).
    /// </summary>
    public static IComparer<Person> NameOrder { get; } = Comparer<Person>.Create((a, b) => CompareNames(a.Id, a.DisplayName, b.Id, b.DisplayName));

    /// <summary><see cref="NameOrder"/> for names only.</summary>
    public static IComparer<PersonName> NamesOrder { get; } = Comparer<PersonName>.Create((a, b) => CompareNames(a.Id, a.DisplayName, b.Id, b.DisplayName));

    private static int CompareNames(Guid aId, string aName, Guid bId, string bName)
    {
        var byName = StringComparer.InvariantCultureIgnoreCase.Compare(aName, bName);
        if (byName != 0) return byName;
        byName = string.CompareOrdinal(aName, bName);
        return byName != 0 ? byName : new SqlGuid(aId).CompareTo(new SqlGuid(bId));
    }

    /// <summary>The person's name (<see cref="UnavailableName"/> when it does not decrypt), or null when the dealership has no such person. Names only.</summary>
    public async Task<string?> NameOfAsync(PlatformDbContext db, Guid userId, CancellationToken ct) =>
        (await NamesOfAsync(db, [userId], ct)).GetValueOrDefault(userId);

    /// <summary>
    /// The names of those of <paramref name="userIds"/> that are people of the dealership (absent ids are left out). Names only: the address is
    /// neither read nor decrypted (a person already read whole in this context is answered from that).
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, string>> NamesOfAsync(PlatformDbContext db, IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var tenantId = TenantOf(db);
        var cache = _caches.GetOrCreateValue(db);
        var missing = userIds.Distinct().Where(id => !cache.People.ContainsKey(id) && !cache.Names.ContainsKey(id)).ToList();
        if (missing.Count > 0)
        {
            var rows = await NameRows(db.Set<User>().Where(u => u.TenantId == tenantId && missing.Contains(u.Id))).ToListAsync(ct);
            foreach (var name in await DecodeNamesAsync(tenantId, rows, ct))
                cache.Names[name.Id] = name;
        }

        var names = new Dictionary<Guid, string>();
        foreach (var id in userIds)
            if (cache.People.TryGetValue(id, out var person))
                names[id] = person.DisplayName;
            else if (cache.Names.TryGetValue(id, out var name))
                names[id] = name.DisplayName;
        return names;
    }

    /// <summary>Every person of the dealership by name only, in <see cref="NamesOrder"/> (the address is neither read nor decrypted).</summary>
    public async Task<IReadOnlyList<PersonName>> AllNamesAsync(PlatformDbContext db, CancellationToken ct)
    {
        var tenantId = TenantOf(db);
        var cache = _caches.GetOrCreateValue(db);
        if (cache.AllNames is { } all)
            return all;
        var rows = await NameRows(db.Set<User>().Where(u => u.TenantId == tenantId)).ToListAsync(ct);
        var names = await DecodeNamesAsync(tenantId, rows, ct);
        names.Sort(NamesOrder);
        foreach (var name in names)
            cache.Names[name.Id] = name;
        return cache.AllNames = names.AsReadOnly();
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
    /// writes nothing): a dealership with no fingerprint key and no person answers null; one with people but no fingerprint key refuses
    /// (below). Never cached.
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
        cache.Names.Remove(userId);
        cache.All = null;
        cache.AllNames = null;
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
            ReportUnreadable(tenantId, namesOnly: false, unreadable);
        return people;
    }

    private static IQueryable<NameRow> NameRows(IQueryable<User> people) =>
        people.AsNoTracking().Select(u => new NameRow(u.Id, u.DisplayNameEncrypted, u.EncryptionKeyId));

    /// <summary>Decodes every row's name; a <see cref="KeyEncryptionUnavailableException"/> propagates.</summary>
    private async Task<List<PersonName>> DecodeNamesAsync(Guid tenantId, List<NameRow> rows, CancellationToken ct)
    {
        var names = new List<PersonName>(rows.Count);
        List<Guid>? unreadable = null;
        var unusableKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var name = await DecodeNameAsync(tenantId, row, unusableKeys, ct);
            if (!name.Readable)
                (unreadable ??= []).Add(name.Id);
            names.Add(name);
        }

        if (unreadable is not null)
            ReportUnreadable(tenantId, namesOnly: true, unreadable);
        return names;
    }

    private async Task<PersonName> DecodeNameAsync(Guid tenantId, NameRow row, HashSet<string> unusableKeys, CancellationToken ct)
    {
        if (row.DisplayNameEncrypted.Length == 0 || string.IsNullOrEmpty(row.EncryptionKeyId) || unusableKeys.Contains(row.EncryptionKeyId))
            return new PersonName(row.Id, UnavailableName, false);
        try
        {
            var name = await encryptor.DecryptAsync(tenantId, Purposes.PersonDisplayName, row.Id, new EncryptedValue(row.DisplayNameEncrypted, row.EncryptionKeyId), ct);
            return new PersonName(row.Id, name, true);
        }
        catch (DataKeyUnusableException)
        {
            unusableKeys.Add(row.EncryptionKeyId);
            return new PersonName(row.Id, UnavailableName, false);
        }
        catch (CryptographicException)
        {
            return new PersonName(row.Id, UnavailableName, false);
        }
    }

    /// <summary>
    /// Logs the unreadable people of a read (ids and a count only), unless this process logged the same set for the same dealership and kind
    /// of read less than <see cref="UnreadableLogInterval"/> ago (final review C M3, A m4). Memory: one entry per dealership and kind.
    /// </summary>
    private void ReportUnreadable(Guid tenantId, bool namesOnly, List<Guid> unreadable)
    {
        var signature = new HashCode();
        foreach (var id in unreadable.Order())
            signature.Add(id);
        var now = Environment.TickCount64;
        var key = (tenantId, namesOnly);
        var entry = (Signature: signature.ToHashCode(), Until: now + (long)UnreadableLogInterval.TotalMilliseconds);
        if (_unreadableLogged.TryGetValue(key, out var last) && last.Signature == entry.Signature && now < last.Until)
            return;
        _unreadableLogged[key] = entry;
        LogUnreadable(log, tenantId, unreadable.Count, string.Join(",", unreadable));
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

    private sealed record NameRow(Guid Id, byte[] DisplayNameEncrypted, string EncryptionKeyId);

    private sealed class Cache
    {
        public Dictionary<Guid, Person> People { get; } = [];
        public IReadOnlyList<Person>? All { get; set; }

        /// <summary>Names only (never an address).</summary>
        public Dictionary<Guid, PersonName> Names { get; } = [];

        public IReadOnlyList<PersonName>? AllNames { get; set; }
    }
}
