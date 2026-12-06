using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Security;

[Collection("platform")]
public class EncryptionTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    /// <summary>The row id the values in these tests are bound to (AAD).</summary>
    private static readonly Guid Row = Guid.NewGuid();

    // A fresh random KEK per test run: nothing key-like is ever committed.
    private static readonly string TestKek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TestClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private static IConfiguration Config(string? kek) =>
        new ConfigurationBuilder().AddInMemoryCollection(kek is null ? [] : new Dictionary<string, string?> { ["Encryption:LocalKek"] = kek }).Build();

    private static LocalKeyEncryptionKeyProvider Kek(string? key = null, string env = "Development") =>
        new(Config(key ?? TestKek), new Env(env));

    private DataKeyStore NewStore(TimeProvider? clock = null, Action? onContext = null) =>
        new(t => { onContext?.Invoke(); return TenantScope.Create(Sql, t); }, Kek(), clock);

    private IFieldEncryptor NewEncryptor(DataKeyStore? store = null) => new AesGcmFieldEncryptor(store ?? NewStore());

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Enc " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private async Task<List<TenantDataKey>> KeysAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<TenantDataKey>().AsNoTracking().Where(k => k.TenantId == tenantId).OrderBy(k => k.ActivatedAt).ToListAsync();
    }

    /// <summary>Plants a copy of a tenant's key row under another tenant, as an attacker with write access to the table would (RLS needs the session tenant on the connection).</summary>
    private async Task CopyKeyRowAsync(Guid from, Guid to, string keyId, bool retired)
    {
        var src = (await KeysAsync(from)).Single(k => k.KeyId == keyId);
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, to);
        var rows = await Db.ExecAsync(conn, """
            INSERT platform.TenantDataKey (Id, TenantId, KeyId, WrappedKey, KekId, ActivatedAt, RetiredAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @b, @k, @w, @kek, SYSUTCDATETIME(), CASE WHEN @r = 1 THEN SYSUTCDATETIME() END, SYSUTCDATETIME(), SYSUTCDATETIME())
            """, ("@b", to), ("@k", keyId), ("@w", src.WrappedKey), ("@kek", src.KekId), ("@r", retired ? 1 : 0));
        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task Ciphertext_is_bound_to_its_row()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var other = Guid.NewGuid();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        Assert.Equal("123-45-6789", await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(t, Purposes.CustomerSsn, other, value, default));

        var batch = await enc.EncryptManyAsync(t, Row, [new(Purposes.CustomerSsn, "a"), new(Purposes.CustomerDateOfBirth, "b")], default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            enc.DecryptAsync(t, Purposes.CustomerDateOfBirth, other, new EncryptedValue(batch.Ciphertexts[1], batch.KeyId), default));

        // Every value names its row: an empty id is a bug in the caller, refused before any key is touched.
        await Assert.ThrowsAsync<ArgumentException>(() => enc.EncryptAsync(t, Purposes.CustomerSsn, Guid.Empty, "x", default));
        await Assert.ThrowsAsync<ArgumentException>(() => enc.EncryptManyAsync(t, Guid.Empty, [new(Purposes.CustomerSsn, "x")], default));
        await Assert.ThrowsAsync<ArgumentException>(() => enc.DecryptAsync(t, Purposes.CustomerSsn, Guid.Empty, value, default));
    }

    [Fact]
    public async Task Round_trip_returns_plaintext()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        Assert.Matches(@"^dek-\d{14}-[0-9a-f]{8}$", value.KeyId);
        Assert.Equal(0x01, value.Ciphertext[0]);
        Assert.Equal("123-45-6789", await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal("", await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "", default), default));
        Assert.Equal("Zoë 日本", await enc.DecryptAsync(t, Purposes.CreditReport, Row, await enc.EncryptAsync(t, Purposes.CreditReport, Row, "Zoë 日本", default), default));
    }

    [Fact]
    public async Task Ciphertext_is_nondeterministic()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var a = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var b = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        Assert.Equal(a.KeyId, b.KeyId);
        Assert.NotEqual(a.Ciphertext, b.Ciphertext);
        Assert.NotEqual(a.Ciphertext.AsSpan(1, 12).ToArray(), b.Ciphertext.AsSpan(1, 12).ToArray()); // distinct nonces
    }

    [Fact]
    public async Task Decrypt_with_other_tenant_fails()
    {
        var a = await TenantAsync();
        var b = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(a, Purposes.CustomerSsn, Row, "123-45-6789", default);
        await enc.EncryptAsync(b, Purposes.CustomerSsn, Row, "x", default); // b has its own key too
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(b, Purposes.CustomerSsn, Row, value, default));
    }

    [Fact]
    public async Task Decrypt_with_other_tenant_fails_even_if_key_row_was_copied()
    {
        // Review Focus 5 at its worst: the data key itself is visible to the other tenant, so only the associated data stops it.
        var a = await TenantAsync();
        var b = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(a, Purposes.CustomerSsn, Row, "123-45-6789", default);
        await CopyKeyRowAsync(a, b, value.KeyId, retired: true);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => NewEncryptor().DecryptAsync(b, Purposes.CustomerSsn, Row, value, default));
        Assert.Equal("123-45-6789", await NewEncryptor().DecryptAsync(a, Purposes.CustomerSsn, Row, value, default));
    }

    [Fact]
    public async Task Decrypt_with_other_purpose_fails()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(t, Purposes.CustomerDateOfBirth, Row, value, default));
    }

    [Fact]
    public async Task Unknown_purpose_is_rejected()
    {
        var t = await TenantAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => NewEncryptor().EncryptAsync(t, "crm.Customer.Whatever", Row, "x", default));
    }

    [Theory]
    [InlineData(0)] // version byte
    [InlineData(1)] // nonce
    [InlineData(14)] // ciphertext
    [InlineData(-1)] // tag (last byte)
    public async Task Tampered_ciphertext_fails(int index)
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var bad = (byte[])value.Ciphertext.Clone();
        bad[index < 0 ? bad.Length + index : index] ^= 0x01;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value with { Ciphertext = bad }, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value with { Ciphertext = value.Ciphertext[..10] }, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value with { KeyId = "dek-unknown" }, default));
    }

    [Fact]
    public async Task Old_ciphertext_decrypts_after_rotation()
    {
        var t = await TenantAsync();
        using var store = NewStore();
        var enc = NewEncryptor(store);
        var old = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "111-22-3333", default);
        var newKeyId = await store.RotateAsync(t, default);
        var fresh = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "444-55-6666", default);

        Assert.NotEqual(old.KeyId, newKeyId);
        Assert.Equal(newKeyId, fresh.KeyId);
        var keys = await KeysAsync(t);
        Assert.Equal(2, keys.Count);
        Assert.Single(keys, k => k.RetiredAt is null);
        Assert.NotNull(keys.Single(k => k.KeyId == old.KeyId).RetiredAt);

        // From this store (cache) and from a cold one (database).
        Assert.Equal("111-22-3333", await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, old, default));
        Assert.Equal("111-22-3333", await NewEncryptor().DecryptAsync(t, Purposes.CustomerSsn, Row, old, default));
        Assert.Equal("444-55-6666", await NewEncryptor().DecryptAsync(t, Purposes.CustomerSsn, Row, fresh, default));
    }

    [Fact]
    public async Task Data_key_is_stored_wrapped_never_plain()
    {
        var t = await TenantAsync();
        using var store = NewStore();
        var enc = NewEncryptor(store);
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var dek = await store.UseKeyAsync(t, value.KeyId, (_, k) => k.ToArray(), default);
        var row = Assert.Single(await KeysAsync(t));
        Assert.Equal(32, dek.Length);
        Assert.True(row.WrappedKey.Length > 32);
        Assert.False(row.WrappedKey.AsSpan().IndexOf(dek) >= 0);
        Assert.Equal(Kek().KekId, row.KekId);
        var ctx = DataKeyContext.ForTenant(t, row.KeyId);
        Assert.Equal(dek, Kek().Unwrap(row.KekId, row.WrappedKey, ctx));
        // The wrapped key is bound to its KEK id and authenticated.
        var tampered = (byte[])row.WrappedKey.Clone();
        tampered[^1] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => Kek().Unwrap(row.KekId, tampered, ctx));
        Assert.ThrowsAny<CryptographicException>(() => Kek().Unwrap("local-other", row.WrappedKey, ctx));
        Assert.ThrowsAny<CryptographicException>(() => Kek(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))).Unwrap(row.KekId, row.WrappedKey, ctx));
        // Bound to its tenant and key id: the same bytes under another tenant, key id or scope do not unwrap.
        Assert.ThrowsAny<CryptographicException>(() => Kek().Unwrap(row.KekId, row.WrappedKey, DataKeyContext.ForTenant(Guid.NewGuid(), row.KeyId)));
        Assert.ThrowsAny<CryptographicException>(() => Kek().Unwrap(row.KekId, row.WrappedKey, DataKeyContext.ForTenant(t, "dek-other")));
        Assert.ThrowsAny<CryptographicException>(() => Kek().Unwrap(row.KekId, row.WrappedKey, new DataKeyContext("dataprotection", row.KeyId)));
    }

    [Fact]
    public async Task Wrapped_key_copied_into_another_tenants_active_row_is_unusable()
    {
        var a = await TenantAsync();
        var b = await TenantAsync();
        var va = await NewEncryptor().EncryptAsync(a, Purposes.CustomerSsn, Row, "x", default);
        // B has no key; an attacker plants A's wrapped key as B's active row: B must not encrypt under A's DEK.
        await CopyKeyRowAsync(a, b, va.KeyId, retired: false);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => NewEncryptor().EncryptAsync(b, Purposes.CustomerSsn, Row, "y", default));
    }

    [Fact]
    public void Unwrap_rejects_a_key_of_the_wrong_length()
    {
        var kek = Kek();
        var ctx = DataKeyContext.ForTenant(Guid.NewGuid(), "dek-x");
        var wrapped = kek.Wrap(new byte[16], ctx).WrappedKey;
        Assert.ThrowsAny<CryptographicException>(() => kek.Unwrap(kek.KekId, wrapped, ctx));
    }

    [Fact]
    public async Task Concurrent_first_use_creates_one_active_key()
    {
        var t = await TenantAsync();
        // Separate stores = separate caches, as separate processes would have.
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async i =>
        {
            using var store = NewStore();
            return await new AesGcmFieldEncryptor(store).EncryptAsync(t, Purposes.CustomerSsn, Row, "s" + i, default);
        }));

        var keys = await KeysAsync(t);
        Assert.Single(keys);
        Assert.All(results, r => Assert.Equal(keys[0].KeyId, r.KeyId));
        for (var i = 0; i < results.Length; i++)
            Assert.Equal("s" + i, await NewEncryptor().DecryptAsync(t, Purposes.CustomerSsn, Row, results[i], default));
    }

    [Fact]
    public async Task Concurrent_rotation_leaves_exactly_one_active_key()
    {
        var t = await TenantAsync();
        using var seed = NewStore();
        await new AesGcmFieldEncryptor(seed).EncryptAsync(t, Purposes.CustomerSsn, Row, "x", default);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
        {
            using var store = NewStore();
            await store.RotateAsync(t, default);
        }));
        var keys = await KeysAsync(t);
        Assert.Single(keys, k => k.RetiredAt is null);
    }

    [Fact]
    public async Task Fields_of_one_row_share_one_key_id()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var batch = await enc.EncryptManyAsync(t, Row,
            [new(Purposes.CustomerSsn, "123-45-6789"), new(Purposes.CustomerDateOfBirth, "1980-01-02"), new(Purposes.CustomerDriverLicenseNumber, "D1234567")], default);
        Assert.Equal(3, batch.Ciphertexts.Count);
        Assert.Equal("1980-01-02", await enc.DecryptAsync(t, Purposes.CustomerDateOfBirth, Row, new EncryptedValue(batch.Ciphertexts[1], batch.KeyId), default));
        await Assert.ThrowsAsync<ArgumentException>(() => enc.EncryptManyAsync(t, Row, [], default));
    }

    [Fact]
    public async Task Unwrapped_keys_are_cached_for_ten_minutes()
    {
        var t = await TenantAsync();
        var clock = new TestClock(DateTimeOffset.UtcNow);
        var contexts = 0;
        using var store = NewStore(clock, () => Interlocked.Increment(ref contexts));
        var enc = NewEncryptor(store);
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);

        var before = contexts;
        await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "again", default);
        await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default);
        Assert.Equal(before, contexts); // served from memory

        clock.Advance(TimeSpan.FromMinutes(9));
        await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default);
        Assert.Equal(before, contexts);

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("123-45-6789", await enc.DecryptAsync(t, Purposes.CustomerSsn, Row, value, default));
        Assert.True(contexts > before); // expired: reloaded and unwrapped again
    }

    [Fact]
    public async Task Cache_is_per_tenant()
    {
        var a = await TenantAsync();
        var b = await TenantAsync();
        using var store = NewStore();
        var enc = NewEncryptor(store);
        var va = await enc.EncryptAsync(a, Purposes.CustomerSsn, Row, "A", default);
        var vb = await enc.EncryptAsync(b, Purposes.CustomerSsn, Row, "B", default);
        Assert.NotEqual(va.KeyId, vb.KeyId);
        // Tenant b asking for a's (cached) key id must not reach a's key.
        await Assert.ThrowsAnyAsync<CryptographicException>(() => enc.DecryptAsync(b, Purposes.CustomerSsn, Row, va, default));
    }

    [Fact]
    public async Task Sensitive_read_writes_audit_row()
    {
        var t = await TenantAsync();
        var user = Guid.NewGuid();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var entityId = Guid.NewGuid();

        await using (var db = TenantScope.Create(Sql, t, user))
            Assert.Equal("123-45-6789", await new SensitiveFieldReader(enc).ReadAsync(db, "CustomerSensitive", entityId, Purposes.CustomerSsn, Row, value, default));

        await using var read = TenantScope.Create(Sql, t);
        var log = Assert.Single(await read.Set<AuditLog>().Where(a => a.EntityId == entityId).ToListAsync());
        Assert.Equal("Read:Ssn", log.Action);
        Assert.Equal("CustomerSensitive", log.EntityType);
        Assert.Equal(user, log.UserId);
        Assert.Null(log.BeforeJson);
        Assert.Null(log.AfterJson);
    }

    [Fact]
    public async Task Sensitive_read_fails_closed_when_the_audit_cannot_be_written()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        // dp_relay may not insert into platform.AuditLog: the reveal must fail rather than go unrecorded.
        await using var db = TenantScope.Create(Sql, t, connectionString: Sql.RelayConnectionString);
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => new SensitiveFieldReader(enc).ReadAsync(db, "CustomerSensitive", Guid.NewGuid(), Purposes.CustomerSsn, Row, value, default));
        Assert.IsType<SqlException>(ex.GetBaseException());
    }

    [Fact]
    public async Task Sensitive_read_of_bad_ciphertext_writes_no_audit_and_returns_nothing()
    {
        var t = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "123-45-6789", default);
        var entityId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, t))
            await Assert.ThrowsAnyAsync<CryptographicException>(() =>
                new SensitiveFieldReader(enc).ReadAsync(db, "CustomerSensitive", entityId, Purposes.CustomerDateOfBirth, Row, value, default));
        await using var read = TenantScope.Create(Sql, t);
        Assert.Empty(await read.Set<AuditLog>().Where(a => a.EntityId == entityId).ToListAsync());
    }

    [Fact]
    public void Missing_local_kek_refuses_to_start()
    {
        Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(Config(null), new Env("Development")));
        Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(Config("  "), new Env("Development")));
        Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(Config("not base64!"), new Env("Development")));
        Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(Config(Convert.ToBase64String(new byte[16])), new Env("Development")));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Prod")]
    [InlineData("Staging")]
    [InlineData("QA")]
    public void Local_kek_is_refused_outside_development_and_test(string environment)
    {
        // FLAG 8: an allow-list (Development, Test), not a deny-list of "Production".
        var ex = Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(Config(TestKek), new Env(environment)));
        Assert.DoesNotContain(TestKek, ex.Message);
        Assert.Contains(LocalKeyEncryptionKeyProvider.AllowLocalKekKey, ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development", null)]
    [InlineData("Test", null)]
    [InlineData("Staging", "true")]
    [InlineData("Production", "True")]
    public void Local_kek_is_accepted_in_development_and_test_or_when_explicitly_allowed(string environment, string? allow)
    {
        var values = new Dictionary<string, string?> { ["Encryption:LocalKek"] = TestKek };
        if (allow is not null) values[LocalKeyEncryptionKeyProvider.AllowLocalKekKey] = allow;
        using var kek = new LocalKeyEncryptionKeyProvider(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new Env(environment));
        Assert.StartsWith("local-", kek.KekId, StringComparison.Ordinal);
    }

    [Fact]
    public void Local_kek_opt_in_must_be_exactly_true()
    {
        var values = new Dictionary<string, string?> { ["Encryption:LocalKek"] = TestKek, [LocalKeyEncryptionKeyProvider.AllowLocalKekKey] = "yes" };
        Assert.Throws<InvalidOperationException>(() => new LocalKeyEncryptionKeyProvider(new ConfigurationBuilder().AddInMemoryCollection(values).Build(), new Env("Staging")));
    }

    [Fact]
    public async Task App_cannot_update_or_delete_data_keys_directly_only_retire_through_the_procedure()
    {
        var t = await TenantAsync();
        var other = await TenantAsync();
        var enc = NewEncryptor();
        var value = await enc.EncryptAsync(t, Purposes.CustomerSsn, Row, "x", default);
        await enc.EncryptAsync(other, Purposes.CustomerSsn, Row, "x", default);

        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, t))
        {
            var denied = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE platform.TenantDataKey SET RetiredAt = NULL"));
            Assert.Contains(denied.Number, new[] { 229, 230 });
            denied = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "DELETE platform.TenantDataKey"));
            Assert.Contains(denied.Number, new[] { 229, 230 });
            var unknown = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "EXEC platform.usp_RetireDataKey @KeyId = N'dek-nope'"));
            Assert.Equal(50051, unknown.Number);
            await Db.ExecAsync(conn, "EXEC platform.usp_RetireDataKey @KeyId = @k", ("@k", value.KeyId));
            var twice = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "EXEC platform.usp_RetireDataKey @KeyId = @k", ("@k", value.KeyId)));
            Assert.Equal(50051, twice.Number);
        }

        // Another tenant's key is out of reach for the procedure (tenant comes from SESSION_CONTEXT).
        var otherKey = Assert.Single(await KeysAsync(other));
        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, t))
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "EXEC platform.usp_RetireDataKey @KeyId = @k", ("@k", otherKey.KeyId)));
            Assert.Equal(50051, ex.Number);
        }

        Assert.Null((await KeysAsync(other)).Single().RetiredAt);
    }

    [Fact]
    public async Task Customer_ssn_end_to_end()
    {
        var (t, r) = await TestData.SeedTenantAsync(Sql, "Ssn " + Guid.NewGuid().ToString("N")[..10]);
        var user = Guid.NewGuid();
        var enc = NewEncryptor();
        Guid customerId;
        await using (var db = TenantScope.Create(Sql, t, user))
        {
            var customer = new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = "Ada", LastName = "Lovelace" };
            db.Add(customer);
            await db.SaveChangesAsync();
            customerId = customer.Id;

            var batch = await enc.EncryptManyAsync(t, customerId,
                [new(Purposes.CustomerSsn, "123-45-6789"), new(Purposes.CustomerDateOfBirth, "1815-12-10")], default);
            db.Add(new CustomerSensitive
            {
                TenantId = t, CustomerId = customerId, SsnLast4 = "6789", EncryptionKeyId = batch.KeyId,
                SsnEncrypted = batch.Ciphertexts[0], DateOfBirthEncrypted = batch.Ciphertexts[1],
            });
            await db.SaveChangesAsync();
        }

        // The plaintext is nowhere in the stored bytes.
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString))
        {
            await using var cmd = new SqlCommand("SELECT SsnEncrypted FROM crm.CustomerSensitive WHERE CustomerId = @c", conn);
            cmd.Parameters.AddWithValue("@c", customerId);
            var stored = (byte[])(await cmd.ExecuteScalarAsync())!;
            Assert.Equal(-1, stored.AsSpan().IndexOf("123-45-6789"u8));
        }

        await using var readDb = TenantScope.Create(Sql, t, user);
        var row = await readDb.Set<CustomerSensitive>().SingleAsync(c => c.CustomerId == customerId);
        var reader = new SensitiveFieldReader(NewEncryptor());
        var ssn = await reader.ReadAsync(readDb, "CustomerSensitive", row.Id, Purposes.CustomerSsn, row.CustomerId, new EncryptedValue(row.SsnEncrypted!, row.EncryptionKeyId), default);
        var dob = await reader.ReadAsync(readDb, "CustomerSensitive", row.Id, Purposes.CustomerDateOfBirth, row.CustomerId, new EncryptedValue(row.DateOfBirthEncrypted!, row.EncryptionKeyId), default);
        Assert.Equal("123-45-6789", ssn);
        Assert.Equal("1815-12-10", dob);

        var actions = (await readDb.Set<AuditLog>().Where(a => a.EntityId == row.Id && a.Action.StartsWith("Read:")).ToListAsync()).Select(a => a.Action).Order().ToList();
        Assert.Equal(["Read:DateOfBirth", "Read:Ssn"], actions);
        // The ciphertext copied to another column does not decrypt.
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            reader.ReadAsync(readDb, "CustomerSensitive", row.Id, Purposes.CustomerDateOfBirth, row.CustomerId, new EncryptedValue(row.SsnEncrypted!, row.EncryptionKeyId), default));
    }
}
