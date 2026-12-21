using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>People data encryption, Task 2: the address fingerprint and the per-dealership fingerprint key.</summary>
[Collection("platform")]
public class PeopleFingerprintTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    /// <summary>
    /// The recorded pairs (<see cref="AddressIndexVectors"/>) on which the fingerprint and today's unique index disagree, accepted by name.
    /// The value is what the fingerprint says: true when it treats the pair as one address. Every other pair must agree with the index.
    /// <list type="bullet">
    /// <item>"surrounding spaces": index different, fingerprint same (harmless: the app trims before saving).</item>
    /// <item>"full-width and ordinary Latin letters": index same, fingerprint different (form C does not fold width).</item>
    /// <item>"sharp s and ss": index same, fingerprint different (upper case keeps the sharp s).</item>
    /// <item>"micro sign and Greek mu": index different, fingerprint same (invariant upper case maps both to U+039C).</item>
    /// <item>"long s and s": index different, fingerprint same (invariant upper case maps U+017F to S).</item>
    /// <item>"Kelvin sign and K", "Ohm sign and Greek capital omega", "CJK compatibility ideograph and its unified ideograph", "Greek ano
    /// teleia and middle dot": index different, fingerprint same (form C replaces each singleton with its canonical character). The address
    /// rule refuses all four (the framework's parser composes them), so only a path that checks with MailAddress alone could store one.</item>
    /// </list>
    /// "dotless i and i" is not here: .NET's invariant upper case keeps the dotless i (U+0131), so the fingerprint, like the index, treats
    /// "k\u0131m" and "kim" as different addresses. (The application's lookup before Task 3 called them the same: SQL's UPPER folds the
    /// dotless i; see <see cref="AddressIndexVector.LookupSameBeforeTask3"/>.)
    /// </summary>
    private static readonly IReadOnlyDictionary<string, bool> AcceptedDifferences = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["surrounding spaces"] = true,
        ["full-width and ordinary Latin letters"] = false,
        ["sharp s and ss"] = false,
        ["micro sign and Greek mu"] = true,
        ["long s and s"] = true,
        ["Kelvin sign and K"] = true,
        ["Ohm sign and Greek capital omega"] = true,
        ["CJK compatibility ideograph and its unified ideograph"] = true,
        ["Greek ano teleia and middle dot"] = true,
    };

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Fp " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private PeopleFingerprints New(IKeyEncryptionKeyProvider? kek = null) => new(t => TenantScope.Create(Sql, t), kek ?? TestPeople.KekProvider());

    private async Task<List<TenantFingerprintKey>> KeysAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<TenantFingerprintKey>().AsNoTracking().Where(k => k.TenantId == tenantId).ToListAsync();
    }

    [Fact]
    public void This_runtime_composes_unicode()
    {
        Assert.Null(PeopleSetup.UnicodeNormalizationProblem());
        Assert.Equal("REN\u00C9.SAMPLE@EXAMPLE.COM", PeopleFingerprints.Normalize("  rene\u0301.sample@example.com "));
        // A runtime whose normalisation does not compose (globalization-invariant mode) is refused, with a message naming no value.
        var problem = PeopleSetup.UnicodeNormalizationProblem(s => s);
        Assert.NotNull(problem);
        Assert.Contains("globalization-invariant", problem, StringComparison.Ordinal);
        Assert.NotNull(PeopleSetup.UnicodeNormalizationProblem(_ => throw new PlatformNotSupportedException()));
    }

    [Fact]
    public void Ill_formed_or_empty_addresses_have_no_fingerprint()
    {
        Assert.Throws<ArgumentException>(() => PeopleFingerprints.Normalize("a\uD800b@example.com"));
        Assert.Throws<ArgumentException>(() => PeopleFingerprints.Normalize("a\uDC00b@example.com"));
        Assert.Throws<ArgumentException>(() => PeopleFingerprints.Normalize("ab@example.com\uD83D"));
        Assert.Throws<ArgumentException>(() => PeopleFingerprints.Normalize("   "));
        // A well-formed pair (an emoji) is fine.
        Assert.Equal("A\U0001F600@EXAMPLE.COM", PeopleFingerprints.Normalize("a\U0001F600@example.com"));
    }

    [Fact]
    public async Task Case_and_surrounding_spaces_and_composition_do_not_change_the_fingerprint()
    {
        var t = await TenantAsync();
        using var fingerprints = New();
        var reference = await fingerprints.OfAsync(t, "rene\u0301.sample@example.com", default);
        Assert.Equal(PeopleFingerprints.Size, reference.Length);
        foreach (var variant in new[] { "ren\u00E9.sample@example.com", "REN\u00C9.SAMPLE@EXAMPLE.COM", "  Rene\u0301.Sample@Example.com\t", "RENE\u0301.sample@EXAMPLE.com " })
            Assert.Equal(reference, await fingerprints.OfAsync(t, variant, default));
    }

    [Fact]
    public async Task Different_addresses_and_different_dealerships_give_different_fingerprints()
    {
        var (a, b) = (await TenantAsync(), await TenantAsync());
        using var fingerprints = New();
        var first = await fingerprints.OfAsync(a, "erin.sample@example.com", default);
        Assert.NotEqual(first, await fingerprints.OfAsync(a, "evan.sample@example.com", default));
        Assert.NotEqual(first, await fingerprints.OfAsync(b, "erin.sample@example.com", default));
    }

    [Fact]
    public async Task Every_recorded_vector_agrees_with_the_index_or_is_an_accepted_difference()
    {
        var t = await TenantAsync();
        using var fingerprints = New();
        Assert.All(AcceptedDifferences.Keys, name => Assert.Contains(AddressIndexVectors.All, v => v.Name == name));
        foreach (var vector in AddressIndexVectors.All)
        {
            var first = await fingerprints.OfAsync(t, vector.First, default);
            var second = await fingerprints.OfAsync(t, vector.Second, default);
            var same = first.AsSpan().SequenceEqual(second);
            if (AcceptedDifferences.TryGetValue(vector.Name, out var fingerprintSays))
            {
                Assert.True(fingerprintSays == same, $"accepted difference '{vector.Name}': the fingerprint says same = {same}");
                Assert.True(vector.IndexRefuses != same, $"accepted difference '{vector.Name}' no longer differs from the index");
            }
            else
            {
                Assert.True(vector.IndexRefuses == same, $"'{vector.Name}': index refuses = {vector.IndexRefuses}, fingerprint same = {same}");
            }
        }
    }

    /// <summary>The key-encryption key, keeping every array <see cref="Unwrap"/> returned (the fingerprints cache takes ownership of it).</summary>
    private sealed class KeepingKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        public List<byte[]> Unwrapped { get; } = [];

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) => inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            var key = inner.Unwrap(kekId, wrapped, context);
            lock (Unwrapped)
                Unwrapped.Add(key);
            return key;
        }
    }

    [Fact]
    public async Task A_cached_key_expires_after_the_cache_lifetime_is_zeroed_then_and_on_dispose()
    {
        // Task 2 review m1: the cache lifetime and the zeroing of a key that leaves the cache.
        var t = await TenantAsync();
        const string address = "kit.sample@example.com";
        using (var creator = New())
            await creator.OfAsync(t, address, default);
        var kek = new KeepingKek(TestPeople.KekProvider());
        var time = new ShiftableTimeProvider();
        var fingerprints = new PeopleFingerprints(x => TenantScope.Create(Sql, x), kek, time);
        try
        {
            var reference = await fingerprints.OfAsync(t, address, default);
            var first = Assert.Single(kek.Unwrapped);
            Assert.Contains(first, b => b != 0);

            // Within the lifetime: served from the cache, the key row is not read again.
            time.Advance(DataKeyStore.CacheLifetime - TimeSpan.FromSeconds(1));
            Assert.Equal(reference, await fingerprints.OfAsync(t, address, default));
            Assert.Single(kek.Unwrapped);

            // Past it: the key row is read and unwrapped again, and the expired copy is zeroed.
            time.Advance(TimeSpan.FromSeconds(2));
            Assert.Equal(reference, await fingerprints.OfAsync(t, address, default));
            Assert.Equal(2, kek.Unwrapped.Count);
            Assert.All(first, b => Assert.Equal(0, b));
            Assert.Contains(kek.Unwrapped[1], b => b != 0);
        }
        finally
        {
            fingerprints.Dispose();
        }

        // Dispose zeroes what was still cached.
        Assert.All(kek.Unwrapped[1], b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task Concurrent_first_use_creates_one_fingerprint_key()
    {
        var t = await TenantAsync();
        // 32 instances (as 32 hosts with their own caches), started together: every one races to create the dealership's key.
        var instances = Enumerable.Range(0, 32).Select(_ => New()).ToList();
        try
        {
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var calls = instances.Select(f => Task.Run(async () =>
            {
                await start.Task;
                return await f.OfAsync(t, "dana.sample@example.com", default);
            })).ToList();
            start.SetResult();
            var results = await Task.WhenAll(calls);
            Assert.Single(await KeysAsync(t));
            Assert.All(results, r => Assert.Equal(results[0], r));
        }
        finally
        {
            instances.ForEach(i => i.Dispose());
        }
    }

    [Fact]
    public async Task The_fingerprint_key_is_stored_wrapped_and_bound_to_its_dealership()
    {
        var (a, b) = (await TenantAsync(), await TenantAsync());
        using (var fingerprints = New())
            await fingerprints.OfAsync(a, "frankie.sample@example.com", default);
        var key = Assert.Single(await KeysAsync(a));
        Assert.StartsWith("fpk-", key.KeyId, StringComparison.Ordinal);
        Assert.NotEqual(PeopleFingerprints.Size, key.WrappedKey.Length); // a wrapped blob, never the bare 32-byte key
        Assert.Equal(TestPeople.KekProvider().KekId, key.KekId);
        // The same wrapped key planted as dealership b's key (as someone with write access to the table could) does not unwrap there.
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, b))
            await Db.ExecAsync(conn, """
                INSERT platform.TenantFingerprintKey (Id, TenantId, KeyId, WrappedKey, KekId, ActivatedAt, CreatedAt, UpdatedAt)
                VALUES (NEWID(), @b, @k, @w, @kek, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())
                """, ("@b", b), ("@k", key.KeyId), ("@w", key.WrappedKey), ("@kek", key.KekId));
        using var fresh = New();
        await Assert.ThrowsAnyAsync<CryptographicException>(() => fresh.OfAsync(b, "frankie.sample@example.com", default));
    }

    [Fact]
    public async Task An_unreachable_key_encryption_key_is_not_cached_as_a_bad_key()
    {
        var t = await TenantAsync();
        byte[] expected;
        using (var first = New())
            expected = await first.OfAsync(t, "gale.sample@example.com", default);

        var kek = new SwitchableKek(TestPeople.KekProvider()) { Unavailable = true };
        using var fingerprints = New(kek);
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => fingerprints.OfAsync(t, "gale.sample@example.com", default));
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => fingerprints.OfAsync(t, "gale.sample@example.com", default));
        kek.Unavailable = false;
        Assert.Equal(expected, await fingerprints.OfAsync(t, "gale.sample@example.com", default));
        Assert.Single(await KeysAsync(t));
    }

    [Fact]
    public async Task An_unreachable_key_encryption_key_creates_no_key()
    {
        var t = await TenantAsync();
        using var fingerprints = New(new SwitchableKek(TestPeople.KekProvider()) { Unavailable = true });
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => fingerprints.OfAsync(t, "hale.sample@example.com", default));
        Assert.Empty(await KeysAsync(t));
    }

    /// <summary>
    /// Final review A m3: the creator itself refuses a new fingerprint key for a dealership whose people have fingerprints (its key row lost),
    /// whoever calls it: a second key would make every existing address look free. Nothing is created.
    /// </summary>
    [Fact]
    public async Task No_new_fingerprint_key_is_created_for_a_dealership_whose_people_have_fingerprints()
    {
        var t = await TenantAsync();
        await TestPeople.AddAsync(Sql, t, "jade.sample@example.com", "Jade Sample");
        Assert.Single(await KeysAsync(t));
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(conn, "DELETE platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", t));

        using var fingerprints = New();
        await Assert.ThrowsAsync<CryptographicException>(() => fingerprints.OfAsync(t, "kai.sample@example.com", default));
        Assert.Empty(await KeysAsync(t));
    }

    /// <summary>Holds every unwrap until released; remembers the last key it unwrapped (the instance takes ownership of it).</summary>
    private sealed class HeldKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _unwraps;
        public int Unwraps => Volatile.Read(ref _unwraps);
        public byte[]? LastUnwrapped { get; private set; }
        public void Release() => _gate.Set();
        public void Dispose() => _gate.Dispose();
        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) => inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            Interlocked.Increment(ref _unwraps);
            Assert.True(_gate.Wait(TimeSpan.FromSeconds(60)), "never released");
            return LastUnwrapped = inner.Unwrap(kekId, wrapped, context);
        }
    }

    /// <summary>Final review A m1: a key whose load finishes after the instance is disposed is zeroed and not cached.</summary>
    [Fact]
    public async Task A_fingerprint_key_whose_load_finishes_after_dispose_is_zeroed()
    {
        var t = await TenantAsync();
        using (var first = New())
            await first.OfAsync(t, "lane.sample@example.com", default);
        using var kek = new HeldKek(TestPeople.KekProvider());
        var fingerprints = New(kek);

        var read = Task.Run(() => fingerprints.TryOfAsync(t, "lane.sample@example.com", default));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (kek.Unwraps == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the load never reached the key-encryption key");
            await Task.Delay(10);
        }

        fingerprints.Dispose();
        kek.Release();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => read);
        var key = Assert.IsType<byte[]>(kek.LastUnwrapped);
        Assert.Equal(PeopleFingerprints.Size, key.Length);
        Assert.All(key, b => Assert.Equal(0, b));
    }

    /// <summary>
    /// Two people added at once to a dealership with no fingerprint key: one caller reads "no key", the other creates the key and writes the
    /// first person with a fingerprint, then the first caller reaches the creator's "people with fingerprints but no key" check. It must read
    /// the key the other caller created, not report the key as missing (ChatTestUsers creates people in parallel this way).
    /// </summary>
    [Fact]
    public async Task First_use_that_lost_the_race_to_the_first_person_uses_that_persons_key()
    {
        var t = await TenantAsync();
        var contexts = 0;
        using var reachedCreator = new SemaphoreSlim(0);
        using var release = new ManualResetEventSlim(false);
        // The second context this instance opens is the creator's: by then it has read "no key row".
        using var late = new PeopleFingerprints(x =>
        {
            if (Interlocked.Increment(ref contexts) == 2)
            {
                reachedCreator.Release();
                Assert.True(release.Wait(TimeSpan.FromSeconds(60)), "never released");
            }

            return TenantScope.Create(Sql, x);
        }, TestPeople.KekProvider());

        var lateCall = Task.Run(() => late.OfAsync(t, "lee.sample@example.com", default));
        Assert.True(await reachedCreator.WaitAsync(TimeSpan.FromSeconds(30)), "the late caller never reached the key creator");
        await TestPeople.AddAsync(Sql, t, "kim.sample@example.com", "Kim Sample");
        release.Set();

        var fingerprint = await lateCall;
        using var fresh = New();
        Assert.Equal(await fresh.OfAsync(t, "lee.sample@example.com", default), fingerprint);
        Assert.Single(await KeysAsync(t));
    }

    [Fact]
    public async Task The_fingerprint_does_not_change_when_the_data_key_rotates()
    {
        var t = await TenantAsync();
        using var fingerprints = New();
        using var store = new DataKeyStore(x => TenantScope.Create(Sql, x), TestPeople.KekProvider());
        var encryptor = new AesGcmFieldEncryptor(store);
        var before = await encryptor.EncryptAsync(t, Purposes.PersonEmail, Guid.NewGuid(), "x", default);
        var fingerprint = await fingerprints.OfAsync(t, "ivy.sample@example.com", default);
        var rotated = await store.RotateAsync(t, default);
        Assert.NotEqual(before.KeyId, rotated);
        using var fresh = New();
        Assert.Equal(fingerprint, await fresh.OfAsync(t, "ivy.sample@example.com", default));
        Assert.Equal(fingerprint, await fingerprints.OfAsync(t, "ivy.sample@example.com", default));
    }
}

/// <summary>A key-encryption key that can be made unreachable (<see cref="KeyEncryptionUnavailableException"/>) and back.</summary>
public sealed class SwitchableKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
{
    public volatile bool Unavailable;

    public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
        Unavailable ? throw new KeyEncryptionUnavailableException("test: the key-encryption key is unreachable") : inner.Wrap(dek, context);

    public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) =>
        Unavailable ? throw new KeyEncryptionUnavailableException("test: the key-encryption key is unreachable") : inner.Unwrap(kekId, wrapped, context);
}
