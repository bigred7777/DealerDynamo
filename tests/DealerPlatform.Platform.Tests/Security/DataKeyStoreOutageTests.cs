using System.Security.Cryptography;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// People data encryption, Task 5: an unreachable key-encryption key is remembered for <see cref="DataKeyStore.UnavailableWindow"/> per
/// process, so a burst of reads during an outage asks it once per window; nothing else is remembered. A fake clock: no real waits.
/// Task 5 review m2: callers that need the same cold key at the same moment share one load (one KEK call), succeeding or failing.
/// </summary>
[Collection("platform")]
public sealed class DataKeyStoreOutageTests(PlatformFixture platform)
{
    private static readonly Guid Row = Guid.NewGuid();

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>Counts the calls that reach it; fails as told (unreachable, or "not authentic").</summary>
    private sealed class CountingKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        private int _unwraps;
        public volatile bool Unavailable;
        public volatile bool NotAuthentic;
        public int Unwraps => Volatile.Read(ref _unwraps);

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
            Unavailable ? throw new KeyEncryptionUnavailableException("test: the key-encryption key is unreachable") : inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            Interlocked.Increment(ref _unwraps);
            if (Unavailable)
                throw new KeyEncryptionUnavailableException("test: the key-encryption key is unreachable");
            if (NotAuthentic)
                throw new CryptographicException("test: not authentic");
            return inner.Unwrap(kekId, wrapped, context);
        }
    }

    /// <summary>A dealership with one value under its data key, encrypted by another store (so the store under test starts cold).</summary>
    private async Task<(Guid TenantId, EncryptedValue Value)> ValueAsync()
    {
        var tenantId = (await TestData.SeedTenantAsync(platform.Sql, "Kek " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        using var seeding = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), TestPeople.KekProvider());
        var value = await new AesGcmFieldEncryptor(seeding).EncryptAsync(tenantId, Purposes.CustomerSsn, Row, "123-45-6789", default);
        return (tenantId, value);
    }

    private (DataKeyStore Store, IFieldEncryptor Encryptor, CountingKek Kek, TestClock Clock) Cold()
    {
        var kek = new CountingKek(TestPeople.KekProvider());
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek, clock);
        return (store, new AesGcmFieldEncryptor(store), kek, clock);
    }

    [Fact]
    public async Task An_unreachable_key_encryption_key_is_asked_once_for_many_reads_within_ten_seconds_and_again_after()
    {
        var (tenantId, value) = await ValueAsync();
        var (store, encryptor, kek, clock) = Cold();
        using var _ = store;
        kek.Unavailable = true;

        for (var i = 0; i < 20; i++)
            await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(1, kek.Unwraps);

        clock.Advance(DataKeyStore.UnavailableWindow - TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(1, kek.Unwraps);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(2, kek.Unwraps); // asked again, and a new window started
    }

    [Fact]
    public async Task A_recovered_key_encryption_key_is_used_on_the_first_attempt_after_the_window()
    {
        var (tenantId, value) = await ValueAsync();
        var (store, encryptor, kek, clock) = Cold();
        using var _ = store;
        kek.Unavailable = true;
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));

        kek.Unavailable = false;
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(1, kek.Unwraps); // still within the window: not asked

        clock.Advance(DataKeyStore.UnavailableWindow);
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(2, kek.Unwraps);
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal(2, kek.Unwraps); // cached as before
    }

    /// <summary>
    /// A key that does not unwrap is not an outage (the other keys are still asked for), but final review A m4: it is remembered as unusable
    /// for the window, so the next reads of that key within it make no key-store round trip; after the window it is asked again.
    /// </summary>
    [Fact]
    public async Task A_key_that_does_not_unwrap_is_remembered_as_unusable_for_the_window_not_as_an_outage()
    {
        var (tenantId, value) = await ValueAsync();
        var (otherTenant, otherValue) = await ValueAsync();
        var (store, encryptor, kek, clock) = Cold();
        using var _store = store;
        kek.NotAuthentic = true;

        for (var i = 0; i < 3; i++)
        {
            var thrown = await Assert.ThrowsAnyAsync<CryptographicException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
            Assert.IsType<DataKeyUnusableException>(thrown);
        }
        Assert.Equal(1, kek.Unwraps); // asked once; remembered as unusable, not as an outage

        kek.NotAuthentic = false;
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(otherTenant, Purposes.CustomerSsn, Row, otherValue, default)); // no outage window
        Assert.Equal(2, kek.Unwraps);
        Assert.IsType<DataKeyUnusableException>(
            await Assert.ThrowsAnyAsync<CryptographicException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default)));
        Assert.Equal(2, kek.Unwraps);

        clock.Advance(DataKeyStore.UnavailableWindow);
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default)); // the key was restored
        Assert.Equal(3, kek.Unwraps);
    }

    /// <summary>
    /// Maps each dealership's data key to a key-encryption key version of its own (the rows' <c>KekId</c> rewritten in the test) and refuses
    /// one version as "unavailable", as Key Vault answers 403 for a disabled version (final review A I1). Counts and can hold unwraps.
    /// </summary>
    private sealed class VersionedKek(IKeyEncryptionKeyProvider inner, string realKekId) : IKeyEncryptionKeyProvider, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(true);
        private int _unwraps;
        public volatile string? Refused;
        public volatile bool AllUnavailable;
        public int Unwraps => Volatile.Read(ref _unwraps);
        public void Hold() => _gate.Reset();
        public void Release() => _gate.Set();
        public void Dispose() => _gate.Dispose();

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) => inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            Interlocked.Increment(ref _unwraps);
            Assert.True(_gate.Wait(TimeSpan.FromSeconds(60)), "never released");
            if (AllUnavailable || kekId == Refused)
                throw new KeyEncryptionUnavailableException("test: this key-encryption key version is refused");
            return inner.Unwrap(realKekId, wrapped, context);
        }
    }

    /// <summary>A value of a new dealership whose data key row says it was wrapped by <paramref name="kekVersion"/>, and the real KEK id.</summary>
    private async Task<(Guid TenantId, EncryptedValue Value, string RealKekId)> ValueUnderAsync(string kekVersion)
    {
        var (tenantId, value) = await ValueAsync();
        await using var conn = await Db.OpenAsync(platform.Sql.AdminConnectionString, tenantId);
        var real = (string)(await Db.ScalarAsync(conn, "SELECT TOP (1) KekId FROM platform.TenantDataKey WHERE TenantId = @t", ("@t", tenantId)))!;
        await Db.ExecAsync(conn, "UPDATE platform.TenantDataKey SET KekId = @k WHERE TenantId = @t", ("@k", kekVersion), ("@t", tenantId));
        return (tenantId, value, real);
    }

    /// <summary>
    /// Final review A I1: one refused key-encryption key version (a disabled one) is remembered for that version only: a dealership whose data
    /// key another version wrapped still loads its key, while the refused one fails fast within the window.
    /// </summary>
    [Fact]
    public async Task A_refused_key_encryption_key_version_does_not_fail_dealerships_under_another_version()
    {
        var (a, valueA, real) = await ValueUnderAsync("kek-version-1");
        var (b, valueB, _) = await ValueUnderAsync("kek-version-2");
        using var kek = new VersionedKek(TestPeople.KekProvider(), real) { Refused = "kek-version-1" };
        using var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek, new TestClock(DateTimeOffset.UtcNow));
        var encryptor = new AesGcmFieldEncryptor(store);

        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(a, Purposes.CustomerSsn, Row, valueA, default));
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(b, Purposes.CustomerSsn, Row, valueB, default));
        Assert.Equal(2, kek.Unwraps);
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(a, Purposes.CustomerSsn, Row, valueA, default));
        Assert.Equal(2, kek.Unwraps); // version 1: remembered, not asked again within the window
    }

    /// <summary>
    /// Final review A I2: once a failure is remembered and its window is over, exactly one caller asks the key-encryption key again; every other
    /// caller (here sixteen cold keys of sixteen dealerships) fails fast until that probe returns, instead of blocking a thread each.
    /// </summary>
    [Fact]
    public async Task After_a_remembered_failure_one_caller_probes_and_the_others_fail_fast()
    {
        var values = new List<(Guid TenantId, EncryptedValue Value)>();
        string real = "";
        for (var i = 0; i <= Burst; i++)
        {
            var (tenantId, value, kekId) = await ValueUnderAsync("kek-version-1");
            values.Add((tenantId, value));
            real = kekId;
        }

        using var kek = new VersionedKek(TestPeople.KekProvider(), real) { AllUnavailable = true };
        var clock = new TestClock(DateTimeOffset.UtcNow);
        using var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek, clock);
        var encryptor = new AesGcmFieldEncryptor(store);
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(values[0].TenantId, Purposes.CustomerSsn, Row, values[0].Value, default));
        Assert.Equal(1, kek.Unwraps);

        clock.Advance(DataKeyStore.UnavailableWindow);
        kek.Hold();
        var reads = values.Skip(1).Select(v => Task.Run(() => encryptor.DecryptAsync(v.TenantId, Purposes.CustomerSsn, Row, v.Value, default))).ToList();
        await UntilAsync(() => kek.Unwraps == 2 && reads.Count(r => r.IsCompleted) == Burst - 1, "the other callers did not fail fast while one probed");
        kek.Release();
        foreach (var read in reads)
            await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => read);
        Assert.Equal(2, kek.Unwraps); // the priming call and one probe

        // The key-encryption key is back: after the next window the probe succeeds and the failure is forgotten.
        kek.AllUnavailable = false;
        clock.Advance(DataKeyStore.UnavailableWindow);
        foreach (var (tenantId, value) in values)
            Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
    }

    [Fact]
    public async Task Keys_already_cached_keep_working_during_the_window()
    {
        var (tenantId, value) = await ValueAsync();
        var (store, encryptor, kek, _) = Cold();
        using var _store = store;
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        var (otherTenant, otherValue) = await ValueAsync();

        kek.Unavailable = true;
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => encryptor.DecryptAsync(otherTenant, Purposes.CustomerSsn, Row, otherValue, default));
        Assert.Equal("123-45-6789", await encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
    }

    // ---------------------------------------------------------------- Task 5 review m2, m4: one KEK call for a burst; the window pinned

    [Fact]
    public void The_window_is_ten_seconds() => Assert.Equal(TimeSpan.FromSeconds(10), DataKeyStore.UnavailableWindow);

    /// <summary>Holds every unwrap until released, counting the calls that reach it; fails as told.</summary>
    private sealed class BlockingKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider, IDisposable
    {
        private readonly ManualResetEventSlim _gate = new(false);
        private int _unwraps;
        private int _wraps;
        public volatile bool Unavailable;
        public int Unwraps => Volatile.Read(ref _unwraps);
        public int Wraps => Volatile.Read(ref _wraps);
        public void Release() => _gate.Set();
        public void Dispose() => _gate.Dispose();

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context)
        {
            Interlocked.Increment(ref _wraps);
            Assert.True(_gate.Wait(TimeSpan.FromSeconds(60)), "never released");
            return inner.Wrap(dek, context);
        }

        /// <summary>The last key this provider unwrapped (the store takes ownership of it: zeroed when the store lets it go).</summary>
        public byte[]? LastUnwrapped { get; private set; }

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            Interlocked.Increment(ref _unwraps);
            Assert.True(_gate.Wait(TimeSpan.FromSeconds(60)), "never released");
            if (Unavailable)
                throw new KeyEncryptionUnavailableException("test: the key-encryption key is unreachable");
            return LastUnwrapped = inner.Unwrap(kekId, wrapped, context);
        }
    }

    private const int Burst = 16;

    /// <summary>Waits (bounded) until every caller of the burst has joined the shared load, which is held in the key-encryption key.</summary>
    private static async Task AllJoinedAsync(DataKeyStore store, BlockingKek kek, int callers)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (store.Waiting < callers || kek.Unwraps + kek.Wraps < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Only {store.Waiting} of {callers} callers joined; {kek.Unwraps} unwraps, {kek.Wraps} wraps.");
            await Task.Delay(10);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sixteen_simultaneous_reads_of_a_cold_key_make_one_key_encryption_key_call(bool unavailable)
    {
        var (tenantId, value) = await ValueAsync();
        using var kek = new BlockingKek(TestPeople.KekProvider()) { Unavailable = unavailable };
        using var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek);
        var encryptor = new AesGcmFieldEncryptor(store);

        var reads = Enumerable.Range(0, Burst).Select(_ => Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default))).ToList();
        await AllJoinedAsync(store, kek, Burst);
        kek.Release();

        if (unavailable)
            foreach (var read in reads)
                await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => read);
        else
            Assert.All(await Task.WhenAll(reads), plain => Assert.Equal("123-45-6789", plain));
        Assert.Equal(1, kek.Unwraps);
        Assert.Equal(0, store.Waiting);
    }

    /// <summary>The first use of a dealership's data key by a burst of writers: one key is created, wrapped once.</summary>
    [Fact]
    public async Task Sixteen_simultaneous_first_writes_of_a_dealership_create_and_wrap_one_key()
    {
        var tenantId = (await TestData.SeedTenantAsync(platform.Sql, "Kek " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        using var kek = new BlockingKek(TestPeople.KekProvider());
        using var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek);
        var encryptor = new AesGcmFieldEncryptor(store);

        var writes = Enumerable.Range(0, Burst).Select(_ => Task.Run(() => encryptor.EncryptAsync(tenantId, Purposes.CustomerSsn, Row, "123-45-6789", default))).ToList();
        await AllJoinedAsync(store, kek, Burst);
        kek.Release();

        Assert.Single((await Task.WhenAll(writes)).Select(w => w.KeyId).Distinct());
        Assert.Equal(1, kek.Wraps);
        Assert.Equal(0, kek.Unwraps);
    }

    [Fact]
    public async Task A_caller_that_gives_up_stops_waiting_and_the_others_still_get_the_key()
    {
        var (tenantId, value) = await ValueAsync();
        using var kek = new BlockingKek(TestPeople.KekProvider());
        using var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek);
        var encryptor = new AesGcmFieldEncryptor(store);
        using var giveUp = new CancellationTokenSource();

        var impatient = Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, giveUp.Token));
        var others = Enumerable.Range(0, Burst - 1).Select(_ => Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default))).ToList();
        await AllJoinedAsync(store, kek, Burst);
        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient); // returns while the key-encryption key still holds the load

        kek.Release();
        Assert.All(await Task.WhenAll(others), plain => Assert.Equal("123-45-6789", plain));
        Assert.Equal(1, kek.Unwraps);
    }

    /// <summary>
    /// Task 6 review m4: the shared load does not run under the token of the caller that started it. The load is held in its database
    /// step (the only step that takes a token); the impatient caller is the one that starts it, and gives up while it is held there.
    /// </summary>
    [Fact]
    public async Task The_shared_load_does_not_use_the_token_of_the_caller_that_started_it()
    {
        var (tenantId, value) = await ValueAsync();
        using var gate = new ManualResetEventSlim(false);
        var opened = 0;
        var kek = new CountingKek(TestPeople.KekProvider());
        using var store = new DataKeyStore(t =>
        {
            Interlocked.Increment(ref opened);
            Assert.True(gate.Wait(TimeSpan.FromSeconds(60)), "never released");
            return TenantScope.Create(platform.Sql, t);
        }, kek);
        var encryptor = new AesGcmFieldEncryptor(store);
        using var giveUp = new CancellationTokenSource();

        var impatient = Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, giveUp.Token));
        await UntilAsync(() => Volatile.Read(ref opened) == 1 && store.Waiting == 1, "the impatient caller did not start the load");
        var others = Enumerable.Range(0, Burst - 1).Select(_ => Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default))).ToList();
        await UntilAsync(() => store.Waiting == Burst, "not every caller joined");
        giveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => impatient);

        gate.Set();
        Assert.All(await Task.WhenAll(others), plain => Assert.Equal("123-45-6789", plain));
        Assert.Equal(1, Volatile.Read(ref opened));
        Assert.Equal(1, kek.Unwraps);
    }

    /// <summary>Task 6 review m3: a shared load that finishes after the store is disposed zeroes its key and caches nothing.</summary>
    [Fact]
    public async Task A_key_whose_load_finishes_after_the_store_is_disposed_is_zeroed_and_not_cached()
    {
        var (tenantId, value) = await ValueAsync();
        using var kek = new BlockingKek(TestPeople.KekProvider());
        var store = new DataKeyStore(t => TenantScope.Create(platform.Sql, t), kek);
        var encryptor = new AesGcmFieldEncryptor(store);

        var read = Task.Run(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
        await AllJoinedAsync(store, kek, 1);
        store.Dispose();
        kek.Release();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => read);
        var dek = Assert.IsType<byte[]>(kek.LastUnwrapped);
        Assert.Equal(32, dek.Length);
        Assert.All(dek, b => Assert.Equal(0, b));
    }

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, what);
            await Task.Delay(10);
        }
    }
}
