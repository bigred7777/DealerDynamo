using System.Security.Cryptography;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>
/// People data encryption, Task 5: an unreachable key-encryption key is remembered for <see cref="DataKeyStore.UnavailableWindow"/> per
/// process, so a burst of reads during an outage asks it once per window; nothing else is remembered. A fake clock: no real waits.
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

    [Fact]
    public async Task A_key_that_does_not_unwrap_is_not_remembered_as_an_outage()
    {
        var (tenantId, value) = await ValueAsync();
        var (store, encryptor, kek, _) = Cold();
        using var _store = store;
        kek.NotAuthentic = true;

        for (var i = 0; i < 3; i++)
        {
            var thrown = await Assert.ThrowsAnyAsync<CryptographicException>(() => encryptor.DecryptAsync(tenantId, Purposes.CustomerSsn, Row, value, default));
            Assert.IsType<DataKeyUnusableException>(thrown);
        }
        Assert.Equal(3, kek.Unwraps); // asked every time: no window

        kek.NotAuthentic = false;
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
}
