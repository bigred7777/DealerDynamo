using System.Data.Common;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Security;

/// <summary>A people core (store, encryptor, fingerprints, directory, writer) over its own key-encryption key switch and a capturing logger.</summary>
internal sealed class PeopleCore : IDisposable
{
    public PeopleCore(SqlServerFixture sql)
    {
        Kek = new SwitchableKek(TestPeople.KekProvider());
        Store = new DataKeyStore(t => TenantScope.Create(sql, t), Kek, Clock);
        Encryptor = new AesGcmFieldEncryptor(Store);
        Fingerprints = new PeopleFingerprints(t => TenantScope.Create(sql, t), Kek);
        Directory = new PeopleDirectory(Encryptor, Fingerprints, Log);
        Writer = new PeopleWriter(Encryptor, Fingerprints, Directory);
    }

    public SwitchableKek Kek { get; }
    /// <summary>The data-key store's clock (real time plus a shift), to let its key-encryption-key outage window pass.</summary>
    public ShiftableTimeProvider Clock { get; } = new();
    public DataKeyStore Store { get; }
    public IFieldEncryptor Encryptor { get; }
    public PeopleFingerprints Fingerprints { get; }
    public ListLogger<PeopleDirectory> Log { get; } = new();
    public PeopleDirectory Directory { get; }
    public PeopleWriter Writer { get; }

    public void Dispose()
    {
        Store.Dispose();
        Fingerprints.Dispose();
    }
}

public sealed class ListLogger<T> : ILogger<T>
{
    private readonly List<(LogLevel Level, string Text)> _lines = [];

    public IReadOnlyList<(LogLevel Level, string Text)> Lines { get { lock (_lines) return [.. _lines]; } }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception) + " " + exception;
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
            text += " " + string.Join(" ", values.Select(v => v.Key + "=" + v.Value));
        lock (_lines) _lines.Add((logLevel, text));
    }
}

/// <summary>Counts the queries a context runs.</summary>
internal sealed class QueryCounter : DbCommandInterceptor
{
    public int Count;

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Count);
        return ValueTask.FromResult(result);
    }
}

/// <summary>People data encryption, Task 2: the one reader that decrypts.</summary>
[Collection("platform")]
public class PeopleDirectoryTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private sealed record Who(Guid? TenantId, Guid? UserId) : ITenantContext;

    private static string Unique(string who) => $"{who}.{Guid.NewGuid().ToString("N")[..10]}@example.com";

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Dir " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(Sql, tenantId);

    private PlatformDbContext Counted(Guid tenantId, QueryCounter counter) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(Sql.AppConnectionString).AddInterceptors(counter).Options, new Who(tenantId, null));

    private async Task<Guid> AddConvertedAsync(PeopleCore core, Guid tenantId, string email, string name)
    {
        var user = await core.Writer.NewAsync(tenantId, email, name, UserStatus.Invited, default);
        await using var db = As(tenantId);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task ExecAsTenantAsync(Guid tenantId, string sql, params (string, object)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(conn, sql, args);
    }

    private async Task<int> FingerprintKeyCountAsync(Guid tenantId)
    {
        await using var db = As(tenantId);
        return await db.Set<TenantFingerprintKey>().CountAsync(k => k.TenantId == tenantId);
    }

    private static void AssertNoValueLogged(PeopleCore core, params string[] values)
    {
        foreach (var (_, text) in core.Log.Lines)
            foreach (var value in values.Append("example.com"))
                Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_new_person_round_trips()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var email = Unique("jo");
        var id = await AddConvertedAsync(core, t, email, "Jo Sample");
        await using var db = As(t);
        Assert.Equal(new Person(id, "Jo Sample", email, true), await core.Directory.PersonOfAsync(db, id, default));
        Assert.Equal("Jo Sample", await core.Directory.NameOfAsync(db, id, default));
        Assert.Null(await core.Directory.PersonOfAsync(db, Guid.NewGuid(), default));
        Assert.Empty(core.Log.Lines);
    }

    [Fact]
    public async Task The_plain_columns_are_never_read()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var email = Unique("lee");
        var id = await AddConvertedAsync(core, t, email, "Lee Sample");
        // The plain columns now say something else: the directory must not read them.
        await ExecAsTenantAsync(t, "UPDATE platform.[User] SET Email = @e, DisplayName = N'Plain Only' WHERE Id = @id", ("@e", Unique("plain")), ("@id", id));
        await using var db = As(t);
        Assert.Equal(new Person(id, "Lee Sample", email, true), await core.Directory.PersonOfAsync(db, id, default));
        Assert.Equal("Lee Sample", Assert.Single(await core.Directory.AllAsync(db, default)).DisplayName);
    }

    [Fact]
    public async Task A_row_with_an_empty_ciphertext_or_key_id_is_unreadable_not_read_from_the_plain_columns()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var id = await AddConvertedAsync(core, t, Unique("mo"), "Mo Sample");
        await ExecAsTenantAsync(t, "UPDATE platform.[User] SET DisplayNameEncrypted = 0x, DisplayName = N'Mo Plain' WHERE Id = @id", ("@id", id));
        await using var db = As(t);
        Assert.Equal(new Person(id, PeopleDirectory.UnavailableName, "", false), await core.Directory.PersonOfAsync(db, id, default));
    }

    [Fact]
    public async Task All_is_in_name_order_with_ties_by_id()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var ids = new Dictionary<string, Guid>
        {
            ["bob"] = await AddConvertedAsync(core, t, Unique("b1"), "bob"),
            ["Zoë"] = await AddConvertedAsync(core, t, Unique("z"), "Zoë"),
            ["alice"] = await AddConvertedAsync(core, t, Unique("a"), "alice"),
            ["Álvaro"] = await AddConvertedAsync(core, t, Unique("al"), "Álvaro"),
            ["Bob"] = await AddConvertedAsync(core, t, Unique("b2"), "Bob"),
            ["émile"] = await AddConvertedAsync(core, t, Unique("e"), "émile"),
        };
        var sam1 = await AddConvertedAsync(core, t, Unique("s1"), "Sam");
        var sam2 = await AddConvertedAsync(core, t, Unique("s2"), "Sam");
        var sam3 = await AddConvertedAsync(core, t, Unique("s3"), "Sam");
        // Ties by id as SQL Server orders a uniqueidentifier (the order the lists had when the database sorted them).
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString, t);
        var sams = (await Db.QueryAsync(admin, "SELECT Id FROM platform.[User] WHERE TenantId = @t AND Id IN (@a, @b, @c) ORDER BY Id",
                ("@t", t), ("@a", sam1), ("@b", sam2), ("@c", sam3)))
            .Select(r => (Guid)r[0]!).ToList();
        Assert.Equal(new[] { sam1, sam2, sam3 }.Order(), sams.Order());

        await using var db = As(t);
        var all = await core.Directory.AllAsync(db, default);
        Assert.Equal(
            [ids["alice"], ids["Álvaro"], ids["Bob"], ids["bob"], ids["émile"], .. sams, ids["Zoë"]],
            all.Select(p => p.Id).ToList());
        Assert.All(all, p => Assert.True(p.Readable));
    }

    [Fact]
    public async Task A_second_read_in_one_context_does_not_query_again()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var a = await AddConvertedAsync(core, t, Unique("na"), "Nat Sample");
        var b = await AddConvertedAsync(core, t, Unique("nb"), "Ned Sample");
        var counter = new QueryCounter();
        await using var db = Counted(t, counter);
        var first = await core.Directory.AllAsync(db, default);
        var queries = counter.Count;
        Assert.True(queries > 0);
        Assert.Same(first, await core.Directory.AllAsync(db, default));
        Assert.Equal("Nat Sample", await core.Directory.NameOfAsync(db, a, default));
        Assert.Equal("Ned Sample", (await core.Directory.PersonOfAsync(db, b, default))!.DisplayName);
        Assert.Equal(2, (await core.Directory.NamesOfAsync(db, [a, b], default)).Count);
        Assert.Equal(queries, counter.Count);
    }

    [Fact]
    public async Task A_new_context_reads_again()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var email = Unique("oa");
        var a = await AddConvertedAsync(core, t, email, "Oli Sample");
        var counter = new QueryCounter();
        await using (var db = Counted(t, counter))
            Assert.Equal("Oli Sample", await core.Directory.NameOfAsync(db, a, default));
        var queries = counter.Count;
        var renamed = await core.Writer.EncryptAsync(t, a, email, "Oli Renamed", default);
        await ExecAsTenantAsync(t, "UPDATE platform.[User] SET EmailEncrypted = @e, DisplayNameEncrypted = @n, EncryptionKeyId = @k WHERE Id = @id",
            ("@e", renamed.EmailEncrypted), ("@n", renamed.DisplayNameEncrypted), ("@k", renamed.EncryptionKeyId), ("@id", a));
        await using (var db = Counted(t, counter))
            Assert.Equal("Oli Renamed", await core.Directory.NameOfAsync(db, a, default));
        Assert.True(counter.Count > queries);
    }

    [Fact]
    public async Task Misses_are_not_cached()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        await using var db = As(t);
        var user = await core.Writer.NewAsync(t, Unique("pat"), "Pat Sample", UserStatus.Invited, default);
        Assert.Null(await core.Directory.PersonOfAsync(db, user.Id, default));
        Assert.Empty(await core.Directory.NamesOfAsync(db, [user.Id], default));
        db.Add(user);
        await db.SaveChangesAsync();
        Assert.Equal("Pat Sample", await core.Directory.NameOfAsync(db, user.Id, default));
        Assert.Equal("Pat Sample", (await core.Directory.NamesOfAsync(db, [user.Id], default))[user.Id]);
    }

    [Fact]
    public async Task Find_by_address_ignores_case_spaces_and_composition_and_never_crosses_dealerships()
    {
        using var core = new PeopleCore(Sql);
        var (a, b) = (await TenantAsync(), await TenantAsync());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var converted = $"rené.{tag}@example.com";
        var convertedA = await AddConvertedAsync(core, a, converted, "René Sample");
        var convertedB = await AddConvertedAsync(core, b, converted, "René Other");

        await using (var db = As(a))
        {
            foreach (var variant in new[] { converted, $"  RENÉ.{tag.ToUpperInvariant()}@EXAMPLE.COM ", $"René.{tag}@Example.com", "  rene\u0301." + tag + "@example.com" })
                Assert.Equal(convertedA, await core.Directory.FindByAddressAsync(db, a, variant, default));
            Assert.Null(await core.Directory.FindByAddressAsync(db, a, $"nobody.{tag}@example.com", default));
            await Assert.ThrowsAsync<ArgumentException>(() => core.Directory.FindByAddressAsync(db, b, converted, default));
        }

        await using (var db = As(b))
            Assert.Equal(convertedB, await core.Directory.FindByAddressAsync(db, b, converted.ToUpperInvariant(), default));
    }

    /// <summary>Task 7: the fingerprint alone decides; a person whose plain address column holds the typed address is not found by it.</summary>
    [Fact]
    public async Task Find_by_address_is_the_fingerprint_match_only()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var typed = Unique("quinn");
        var other = await AddConvertedAsync(core, t, Unique("other"), "Other Sample");
        await ExecAsTenantAsync(t, "UPDATE platform.[User] SET Email = @e WHERE Id = @id", ("@e", typed), ("@id", other));
        await using var db = As(t);
        Assert.Null(await core.Directory.FindByAddressAsync(db, t, typed, default));
        Assert.Null(await core.Directory.FindByAddressAsync(db, t, typed.ToUpperInvariant(), default));
    }

    [Fact]
    public async Task A_lookup_in_a_dealership_without_people_finds_nobody_and_writes_nothing()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        await using (var db = As(t))
            Assert.Null(await core.Directory.FindByAddressAsync(db, t, Unique("rae"), default));
        Assert.Equal(0, await FingerprintKeyCountAsync(t));
    }

    /// <summary>
    /// Ruling Q9 (Task 7): a dealership with people but no fingerprint key row (lost) refuses the lookup, so no write can make a new key under
    /// which every existing address looks free. One error line, ids only.
    /// </summary>
    [Fact]
    public async Task A_dealership_with_people_and_no_fingerprint_key_refuses_the_lookup()
    {
        var t = await TenantAsync();
        var email = Unique("sid");
        using (var core = new PeopleCore(Sql))
            await AddConvertedAsync(core, t, email, "Sid Sample");
        await ExecAsTenantAsync(t, "DELETE platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", t));

        using var cold = new PeopleCore(Sql);
        await using (var db = As(t))
            await Assert.ThrowsAnyAsync<System.Security.Cryptography.CryptographicException>(() =>
                cold.Directory.FindByAddressAsync(db, t, email, default));
        Assert.Equal(0, await FingerprintKeyCountAsync(t));
        var line = Assert.Single(cold.Log.Lines, l => l.Level == LogLevel.Error);
        Assert.Contains(t.ToString(), line.Text, StringComparison.Ordinal);
        AssertNoValueLogged(cold, email, "Sid Sample");
    }

    [Fact]
    public async Task Find_by_address_is_never_cached()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        await AddConvertedAsync(core, t, Unique("sky"), "Sky Sample"); // the dealership has a fingerprint key
        var converted = Unique("tam");
        await using var db = As(t);
        Assert.Null(await core.Directory.FindByAddressAsync(db, t, converted, default));
        var convertedId = await AddConvertedAsync(core, t, converted, "Tam Sample");
        Assert.Equal(convertedId, await core.Directory.FindByAddressAsync(db, t, converted, default));
    }

    public static TheoryData<string> Tamperings => ["key id changed", "one byte flipped", "copied to another dealership", "swapped between two people"];

    [Theory]
    [MemberData(nameof(Tamperings))]
    public async Task A_value_that_does_not_decrypt_makes_only_that_person_unreadable(string tampering)
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var emails = new[] { Unique("vic"), Unique("wren"), Unique("xan") };
        var victim = await AddConvertedAsync(core, t, emails[0], "Vic Sample");
        var second = await AddConvertedAsync(core, t, emails[1], "Wren Sample");
        var bystander = await AddConvertedAsync(core, t, emails[2], "Xan Sample");
        var unreadable = new List<Guid> { victim };
        switch (tampering)
        {
            case "key id changed":
                await ExecAsTenantAsync(t, "UPDATE platform.[User] SET EncryptionKeyId = N'dek-20261214000000-00000000' WHERE Id = @id", ("@id", victim));
                break;
            case "one byte flipped":
                await ExecAsTenantAsync(t, """
                    UPDATE platform.[User] SET EmailEncrypted = SUBSTRING(EmailEncrypted, 1, 20)
                        + CAST(CAST(SUBSTRING(EmailEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(EmailEncrypted, 22, 8000)
                    WHERE Id = @id
                    """, ("@id", victim));
                break;
            case "copied to another dealership":
            {
                var other = await TenantAsync();
                victim = await AddConvertedAsync(core, other, Unique("yul"), "Yul Sample");
                unreadable = [victim];
                await using var source = await Db.OpenAsync(Sql.AdminConnectionString, t);
                var row = Assert.Single(await Db.QueryAsync(source, "SELECT EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId FROM platform.[User] WHERE Id = @id", ("@id", second)));
                await ExecAsTenantAsync(other, "UPDATE platform.[User] SET EmailEncrypted = @e, DisplayNameEncrypted = @n, EncryptionKeyId = @k WHERE Id = @id",
                    ("@e", row[0]!), ("@n", row[1]!), ("@k", row[2]!), ("@id", victim));
                t = other;
                bystander = await AddConvertedAsync(core, other, Unique("zed"), "Zed Sample");
                second = bystander;
                emails = [emails[1], "Yul Sample", "Zed Sample"];
                break;
            }
            case "swapped between two people":
                await ExecAsTenantAsync(t, """
                    UPDATE a SET a.EmailEncrypted = b.EmailEncrypted, a.DisplayNameEncrypted = b.DisplayNameEncrypted
                    FROM platform.[User] a CROSS JOIN platform.[User] b
                    WHERE (a.Id = @x AND b.Id = @y) OR (a.Id = @y AND b.Id = @x)
                    """, ("@x", victim), ("@y", second));
                unreadable = [victim, second];
                break;
        }

        await using var db = As(t);
        var all = await core.Directory.AllAsync(db, default);
        Assert.Equal(unreadable.Order(), all.Where(p => !p.Readable).Select(p => p.Id).Order());
        Assert.All(all.Where(p => !p.Readable), p => Assert.Equal((PeopleDirectory.UnavailableName, ""), (p.DisplayName, p.Email)));
        Assert.Contains(all, p => p.Id == bystander && p.Readable);
        var error = Assert.Single(core.Log.Lines);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains(t.ToString(), error.Text, StringComparison.OrdinalIgnoreCase);
        Assert.All(unreadable, id => Assert.Contains(id.ToString(), error.Text, StringComparison.OrdinalIgnoreCase));
        Assert.Contains($"{unreadable.Count} person(s)", error.Text, StringComparison.Ordinal);
        AssertNoValueLogged(core, [.. emails, "Vic", "Wren", "Xan", "Yul", "Zed", "Sample", "@"]);
    }

    [Fact]
    public async Task An_unreachable_key_encryption_key_propagates_and_nothing_is_cached()
    {
        var t = await TenantAsync();
        var email = Unique("abe");
        Guid id;
        using (var writer = new PeopleCore(Sql))
            id = await AddConvertedAsync(writer, t, email, "Abe Sample");

        using var core = new PeopleCore(Sql); // its own data key cache: the key must be unwrapped
        core.Kek.Unavailable = true;
        await using var db = As(t);
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => core.Directory.AllAsync(db, default));
        await Assert.ThrowsAsync<KeyEncryptionUnavailableException>(() => core.Directory.PersonOfAsync(db, id, default));
        core.Kek.Unavailable = false;
        core.Clock.Advance(DataKeyStore.UnavailableWindow); // the store's outage window (Task 5) passes
        Assert.Equal(new Person(id, "Abe Sample", email, true), Assert.Single(await core.Directory.AllAsync(db, default)));
        Assert.Empty(core.Log.Lines);
    }

    /// <summary>
    /// People data encryption, Task 4: a data key that does not work (here: a key-encryption key that refuses the wrapped key as not
    /// authentic) is tried once per call, not once per person: 200 people under it cost one unwrap attempt, and every one of them is
    /// unreadable. The next call tries again (nothing is remembered across calls).
    /// </summary>
    [Fact]
    public async Task People_under_a_data_key_that_does_not_unwrap_cost_one_attempt_per_call_not_one_per_person()
    {
        var t = await TenantAsync();
        using (var writer = new PeopleCore(Sql))
            for (var i = 0; i < 200; i++)
                await AddConvertedAsync(writer, t, Unique("bulk" + i), $"Bulk Sample {i:D3}");

        var kek = new RefusingKek(TestPeople.KekProvider());
        using var store = new DataKeyStore(x => TenantScope.Create(Sql, x), kek);
        using var fingerprints = new PeopleFingerprints(x => TenantScope.Create(Sql, x), kek);
        var log = new ListLogger<PeopleDirectory>();
        var directory = new PeopleDirectory(new AesGcmFieldEncryptor(store), fingerprints, log);

        await using (var db = As(t))
        {
            var all = await directory.AllAsync(db, default);
            Assert.Equal(200, all.Count);
            Assert.All(all, p => Assert.Equal((PeopleDirectory.UnavailableName, "", false), (p.DisplayName, p.Email, p.Readable)));
        }
        Assert.Equal(1, kek.UnwrapAttempts);

        await using (var db = As(t))
            Assert.Equal(200, (await directory.AllAsync(db, default)).Count(p => !p.Readable));
        Assert.Equal(2, kek.UnwrapAttempts);
    }

    /// <summary>One value that does not decrypt under a good key is not a broken key: the people after it under that key stay readable.</summary>
    [Fact]
    public async Task One_altered_value_does_not_make_the_rest_under_its_key_unreadable()
    {
        using var core = new PeopleCore(Sql);
        var t = await TenantAsync();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
            ids.Add(await AddConvertedAsync(core, t, Unique("alt" + i), $"Alt Sample {i}"));
        // Decoding runs in the order the query returns the rows (sorting by name comes afterwards), and that order is not fixed. So each person
        // in turn is altered and then restored (flipping the same bit back): whichever row is decoded first, one run alters exactly that one,
        // and the people decoded after it under the same key must stay readable.
        const string flip = """
            UPDATE platform.[User] SET EmailEncrypted = SUBSTRING(EmailEncrypted, 1, 20)
                + CAST(CAST(SUBSTRING(EmailEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(EmailEncrypted, 22, 8000)
            WHERE Id = @id
            """;
        foreach (var altered in ids)
        {
            await ExecAsTenantAsync(t, flip, ("@id", altered));
            await using (var db = As(t))
            {
                var all = await core.Directory.AllAsync(db, default);
                Assert.Equal([altered], all.Where(p => !p.Readable).Select(p => p.Id));
                Assert.Equal(4, all.Count(p => p.Readable));
            }
            await ExecAsTenantAsync(t, flip, ("@id", altered));
        }
    }

    /// <summary>A key-encryption key that refuses every wrapped key as not authentic (a <see cref="CryptographicException"/>), counting attempts.</summary>
    private sealed class RefusingKek(IKeyEncryptionKeyProvider inner) : IKeyEncryptionKeyProvider
    {
        private int _unwrapAttempts;

        public int UnwrapAttempts => Volatile.Read(ref _unwrapAttempts);

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) => inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context)
        {
            Interlocked.Increment(ref _unwrapAttempts);
            throw new System.Security.Cryptography.AuthenticationTagMismatchException("test: the wrapped key is not authentic");
        }
    }
}
