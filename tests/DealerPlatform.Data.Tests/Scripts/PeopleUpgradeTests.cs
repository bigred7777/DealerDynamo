using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Migrator;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// People data encryption Task 6, rollout step (b): the migrator converts every existing person, and <c>--verify-people</c> checks the result.
/// Each test runs on a database of its own, restored from one migrated to <c>PeopleEncryptedColumns</c> (or to the migration before it) and
/// seeded by plain SQL, as a database written by older builds would be.
/// </summary>
[Collection("sql")]
public sealed class PeopleUpgradeTests(SqlServerFixture sql)
{
    // ---------------------------------------------------------------- templates

    private static readonly SemaphoreSlim TemplateGate = new(1, 1);
    private static (string BeforeColumns, string WithColumns)? _templates;

    /// <summary>A database restored from the template at <c>PeopleEncryptedColumns</c> (or, with <paramref name="beforeColumns"/>, the migration before it).</summary>
    private Task<ScratchDatabase> DatabaseAsync(bool beforeColumns = false) => DatabaseAsync(sql, beforeColumns);

    /// <inheritdoc cref="DatabaseAsync(bool)"/>
    internal static async Task<ScratchDatabase> DatabaseAsync(SqlServerFixture sql, bool beforeColumns = false)
    {
        await TemplateGate.WaitAsync();
        try
        {
            if (_templates is null)
            {
                await using var template = await ScratchDatabase.CreateAsync(sql, "PeopleTpl");
                await using (var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(template.ConnectionString).Options,
                                 new NullTenantContext()))
                {
                    var migrations = db.Database.GetMigrations().ToList();
                    var columns = migrations.IndexOf(DatabaseMigrator.PeopleEncryptedColumnsMigration);
                    Assert.True(columns > 0);
                    var migrator = db.GetService<IMigrator>();
                    await migrator.MigrateAsync(migrations[columns - 1]);
                    var before = await template.BackupAsync("before");
                    await migrator.MigrateAsync(DatabaseMigrator.PeopleEncryptedColumnsMigration);
                    _templates = (before, await template.BackupAsync("columns"));
                }
            }
        }
        finally
        {
            TemplateGate.Release();
        }

        return await ScratchDatabase.RestoreAsync(sql, "PeopleUpgrade", beforeColumns ? _templates.Value.BeforeColumns : _templates.Value.WithColumns);
    }

    // ---------------------------------------------------------------- seeding (plain SQL, as older builds left the data)

    internal static async Task<Guid> TenantAsync(ScratchDatabase db, string status = "Active", Guid? id = null)
    {
        var tenantId = id ?? Guid.NewGuid();
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        await Db.ExecAsync(conn, "INSERT platform.Tenant (Id, Name, Status, CreatedAt, UpdatedAt) VALUES (@id, @n, @s, SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@id", tenantId), ("@n", "Upgrade " + tenantId.ToString("N")[..8]), ("@s", status));
        return tenantId;
    }

    internal static async Task<Guid> PlainAsync(ScratchDatabase db, Guid tenantId, string email, string name, byte[]? fingerprint = null)
    {
        var id = PeopleWriter.NewId();
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        var sql = fingerprint is null
            ? "INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, CreatedAt, UpdatedAt) VALUES (@id, @t, @e, @n, N'Active', '2026-12-01', '2026-12-01')"
            : "INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, EmailFingerprint, CreatedAt, UpdatedAt) VALUES (@id, @t, @e, @n, N'Active', @f, '2026-12-01', '2026-12-01')";
        var args = new List<(string, object)> { ("@id", id), ("@t", tenantId), ("@e", email), ("@n", name) };
        if (fingerprint is not null)
            args.Add(("@f", fingerprint));
        await Db.ExecAsync(conn, sql, [.. args]);
        return id;
    }

    /// <summary><paramref name="count"/> plain people named "Person n" at person.n.{tenant}@example.com.</summary>
    internal static async Task ManyPlainAsync(ScratchDatabase db, Guid tenantId, int count)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        await Db.ExecAsync(conn, """
            INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, CreatedAt, UpdatedAt)
            SELECT NEWID(), @t, CONCAT(N'person.', n, N'.', LEFT(CAST(@t AS nvarchar(36)), 8), N'@example.com'), CONCAT(N'Person ', n), N'Active', '2026-12-01', '2026-12-01'
            FROM (SELECT TOP (@count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS numbers;
            """, ("@t", tenantId), ("@count", count));
    }

    /// <summary>A converted person, written as the application (G1) writes one.</summary>
    internal static async Task<Guid> ConvertedAsync(ScratchDatabase db, MigratorPeople people, Guid tenantId, string email, string name)
    {
        var id = PeopleWriter.NewId();
        var values = await people.Writer.EncryptAsync(tenantId, id, email, name, default);
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        await Db.ExecAsync(conn, """
            INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, CreatedAt, UpdatedAt)
            VALUES (@id, @t, @e, @n, N'Active', @ee, @ne, @k, @f, '2026-12-01', '2026-12-01')
            """, ("@id", id), ("@t", tenantId), ("@e", email), ("@n", name), ("@ee", values.EmailEncrypted), ("@ne", values.DisplayNameEncrypted),
            ("@k", values.EncryptionKeyId), ("@f", values.EmailFingerprint));
        return id;
    }

    internal static async Task ExecAsTenantAsync(ScratchDatabase db, Guid tenantId, string text, params (string, object)[] args)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        await Db.ExecAsync(conn, text, args);
    }

    internal sealed record Stored(Guid Id, string Email, string DisplayName, byte[]? EmailEncrypted, byte[]? DisplayNameEncrypted, string? KeyId,
        byte[]? Fingerprint, byte[] RowVersion, DateTime UpdatedAt)
    {
        public bool Plain => EmailEncrypted is null && DisplayNameEncrypted is null && KeyId is null && Fingerprint is null;
        public string Version => Convert.ToHexString(RowVersion);
    }

    internal static async Task<List<Stored>> PeopleOfAsync(ScratchDatabase db, Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (await Db.QueryAsync(conn, """
                SELECT Id, Email, DisplayName, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, RowVersion, UpdatedAt
                FROM platform.[User] WHERE TenantId = @t ORDER BY Id
                """, ("@t", tenantId)))
            .Select(r => new Stored((Guid)r[0]!, (string)r[1]!, (string)r[2]!, (byte[]?)r[3], (byte[]?)r[4], (string?)r[5], (byte[]?)r[6], (byte[])r[7]!, (DateTime)r[8]!))
            .ToList();
    }

    internal static async Task<Stored> PersonAsync(ScratchDatabase db, Guid tenantId, Guid id) => (await PeopleOfAsync(db, tenantId)).Single(p => p.Id == id);

    /// <summary>Every person of the dealership is converted: the decrypted values are the plain ones and the fingerprint is the address's.</summary>
    internal static async Task AssertConvertedAsync(MigratorPeople people, ScratchDatabase db, Guid tenantId, IEnumerable<Guid>? only = null)
    {
        var rows = await PeopleOfAsync(db, tenantId);
        if (only is not null)
            rows = rows.Where(r => only.Contains(r.Id)).ToList();
        Assert.NotEmpty(rows);
        foreach (var row in rows)
        {
            Assert.False(row.EmailEncrypted is null || row.DisplayNameEncrypted is null || row.KeyId is null || row.Fingerprint is null, $"{row.Id} not converted");
            var person = await people.Directory.DecryptStoredAsync(tenantId, row.Id, row.EmailEncrypted!, row.DisplayNameEncrypted!, row.KeyId!, default);
            Assert.Equal(row.Email, person.Email);
            Assert.Equal(row.DisplayName, person.DisplayName);
            Assert.Equal(await people.Fingerprints.TryOfAsync(tenantId, row.Email, default), row.Fingerprint);
        }
    }

    internal static MigratorPeople People(ScratchDatabase db, string? kek = null) =>
        MigratorPeople.Create(db.ConnectionString, kek is null ? TestPeople.MigratorEnvironment() : TestPeople.MigratorEnvironment(("Encryption__LocalKek", kek)));

    internal static async Task<(int Exit, string Output, string Error)> MigratorAsync(ScratchDatabase db, params string[] switches) =>
        await MigratorAsync(db, TestPeople.MigratorEnvironment(), switches);

    /// <summary>
    /// The migrator as the tests of rollout steps (b) and (c) need it: step (d) held back (internal test seam, Task 8 ruling Q5), so the database
    /// keeps its plain columns however often the migrator runs. <see cref="MigratorWithStepDAsync"/> runs it as deployed.
    /// </summary>
    internal static async Task<(int Exit, string Output, string Error)> MigratorAsync(ScratchDatabase db, Func<string, string?> environment, params string[] switches)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await MigratorCli.RunAsync([db.ConnectionString, .. switches], environment, output, error, default, compose: null, wrapKek: null, holdStepD: true);
        return (exit, output.ToString(), error.ToString());
    }

    /// <summary>
    /// The migrator exactly as deployed (no test seam) with the operator's <c>--remove-plain-people</c>: rollout step (d) included when the run
    /// starts with a completed step (c) run recorded. <see cref="MigratorAsDeployedAsync"/> runs it without the switch.
    /// </summary>
    internal static async Task<(int Exit, string Output, string Error)> MigratorWithStepDAsync(ScratchDatabase db, Func<string, string?> environment, params string[] switches) =>
        await MigratorAsDeployedAsync(db, environment, [DatabaseMigrator.RemovePlainPeopleSwitch, .. switches]);

    /// <summary>The migrator exactly as deployed (no test seam), with exactly <paramref name="switches"/>.</summary>
    internal static async Task<(int Exit, string Output, string Error)> MigratorAsDeployedAsync(ScratchDatabase db, Func<string, string?> environment, params string[] switches)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await MigratorCli.RunAsync([db.ConnectionString, .. switches], environment, output, error);
        return (exit, output.ToString(), error.ToString());
    }

    /// <inheritdoc cref="MigratorWithStepDAsync(ScratchDatabase, Func{string, string?}, string[])"/>
    internal static Task<(int Exit, string Output, string Error)> MigratorWithStepDAsync(ScratchDatabase db, params string[] switches) =>
        MigratorWithStepDAsync(db, TestPeople.MigratorEnvironment(), switches);

    /// <summary>No name, no address and no mail domain in what the migrator printed (fixtures use example.com and "Sample" names).</summary>
    internal static void AssertNoPersonalData(string text)
    {
        Assert.DoesNotContain("example.com", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sample", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Person ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("@", text, StringComparison.Ordinal);
    }

    private static async Task<int> AuditRowsAsync(ScratchDatabase db, Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))!;
    }

    // ---------------------------------------------------------------- the conversion

    [Fact]
    public async Task A_database_with_plain_people_converts_and_verifies()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var large = await TenantAsync(db);
        await ManyPlainAsync(db, large, 450); // three batches
        var closed = await TenantAsync(db, "Closed");
        await PlainAsync(db, closed, "avery.sample@example.com", "Avery Sample");
        await PlainAsync(db, closed, "blake.sample@example.com", "Blake Sample");
        var mixed = await TenantAsync(db); // has a data key already; the others get one on first use
        var already = await ConvertedAsync(db, people, mixed, "casey.sample@example.com", "Casey Sample");
        await PlainAsync(db, mixed, "drew.sample@example.com", "Drew Sample");
        var empty = await TenantAsync(db);
        var alreadyBefore = await PersonAsync(db, mixed, already);

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Equal(3, output.Split('\n').Count(l => l.Contains($"Dealership {large}: batch committed", StringComparison.Ordinal)));
        Assert.Contains("453 converted, 0 repaired", output, StringComparison.Ordinal);
        await AssertConvertedAsync(people, db, large);
        await AssertConvertedAsync(people, db, closed);
        await AssertConvertedAsync(people, db, mixed);
        Assert.Equal(alreadyBefore.Version, (await PersonAsync(db, mixed, already)).Version); // a consistent converted row is not written
        Assert.Empty(await PeopleOfAsync(db, empty));
        Assert.Equal(0, await KeyRowsAsync(db, empty)); // nobody to convert: no key is created
        AssertNoPersonalData(output + error);

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.True(verify.Exit == 0, verify.Output + verify.Error);
        Assert.Contains("People: 454 in 4 dealerships; 454 converted, 0 not converted, 0 half converted.", verify.Output, StringComparison.Ordinal);
        Assert.Contains("People verification: clean.", verify.Output, StringComparison.Ordinal);
        Assert.Contains($"Collation: database {PeopleBackfill.ExpectedCollation}", verify.Output, StringComparison.Ordinal);
        AssertNoPersonalData(verify.Output + verify.Error);
    }

    internal static async Task<int> KeyRowsAsync(ScratchDatabase db, Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(conn,
            "SELECT (SELECT COUNT(*) FROM platform.TenantDataKey WHERE TenantId = @t) + (SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t)",
            ("@t", tenantId)))!;
    }

    [Fact]
    public async Task Running_twice_changes_nothing_the_second_time()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 5);
        Assert.Equal(0, (await MigratorAsync(db)).Exit);
        var first = (await PeopleOfAsync(db, tenantId)).Select(p => (p.Id, p.Version)).ToList();

        var (exit, output, _) = await MigratorAsync(db);

        Assert.Equal(0, exit);
        // People data encryption Task 7: the first run applied rollout step (c), so the second does no people work at all.
        Assert.DoesNotContain("People backfill", output, StringComparison.Ordinal);
        Assert.Equal(first, (await PeopleOfAsync(db, tenantId)).Select(p => (p.Id, p.Version)).ToList());
    }

    [Fact]
    public async Task A_run_stopped_after_the_first_batch_is_finished_by_the_next_run()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 450);
        using var cancel = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DatabaseMigrator.MigrateAsync(db.ConnectionString, TestPeople.MigratorEnvironment(), new CancelOnBatch(cancel), cancel.Token));

        Assert.Equal(PeopleBackfill.BatchSize, (await PeopleOfAsync(db, tenantId)).Count(p => !p.Plain));
        var (exit, output, error) = await MigratorAsync(db);
        Assert.True(exit == 0, output + error);
        Assert.Contains("250 converted", output, StringComparison.Ordinal);
        await AssertConvertedAsync(people, db, tenantId);
    }

    /// <summary>Cancels the run as soon as the first batch is committed.</summary>
    private sealed class CancelOnBatch(CancellationTokenSource cancel) : StringWriter
    {
        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            if (value?.Contains("batch committed", StringComparison.Ordinal) == true)
                cancel.Cancel();
        }

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Two_addresses_that_only_the_fingerprint_treats_as_one_are_reported_and_the_rest_convert()
    {
        // A recorded pair the plain index allows but the fingerprint calls one address.
        var pair = AddressIndexVectors.All.First(v => !v.IndexRefuses
            && PeopleFingerprints.Normalize(v.First) == PeopleFingerprints.Normalize(v.Second));
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        var first = await PlainAsync(db, tenantId, pair.First, "Avery Sample");
        var second = await PlainAsync(db, tenantId, pair.Second, "Blake Sample");
        var other = await PlainAsync(db, tenantId, "casey.sample@example.com", "Casey Sample");
        var blank = await PlainAsync(db, tenantId, "   ", "Drew Sample"); // an address with no fingerprint at all
        var elsewhere = await TenantAsync(db);
        await PlainAsync(db, elsewhere, "erin.sample@example.com", "Erin Sample");
        var before = (await PeopleOfAsync(db, tenantId)).ToDictionary(p => p.Id, p => p.Version);

        var (exit, output, error) = await MigratorAsync(db);

        Assert.Equal(5, exit);
        Assert.Contains("0 changed during the run, 3 still not converted", output, StringComparison.Ordinal); // Task 6 review m6
        var line = Assert.Single(output.Split('\n'), l => l.Contains("fingerprint collision", StringComparison.Ordinal));
        Assert.Contains(first.ToString(), line, StringComparison.Ordinal);
        Assert.Contains(second.ToString(), line, StringComparison.Ordinal);
        Assert.Contains("left exactly as it was", line, StringComparison.Ordinal);
        Assert.Contains(blank.ToString(), Assert.Single(output.Split('\n'),
            l => l.StartsWith($"Dealership {tenantId}", StringComparison.Ordinal) && l.Contains("no fingerprint (empty", StringComparison.Ordinal)), StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
        foreach (var id in new[] { first, second, blank })
        {
            var stored = await PersonAsync(db, tenantId, id);
            Assert.True(stored.Plain);
            Assert.Equal(before[id], stored.Version);
        }

        await AssertConvertedAsync(people, db, tenantId, [other]);
        await AssertConvertedAsync(people, db, elsewhere);
        await AssertStepCNotAppliedAsync(db, output, error);

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.Equal(5, verify.Exit);
        Assert.Contains("fingerprint collision): 2.", verify.Output, StringComparison.Ordinal);
        Assert.Contains($"{first}", verify.Output, StringComparison.Ordinal);
        AssertNoPersonalData(verify.Output);
    }

    [Fact]
    public async Task A_person_renamed_by_the_application_during_the_backfill_keeps_the_new_name()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        var id = await PlainAsync(db, tenantId, "avery.sample@example.com", "Avery Sample");

        await using (var app = TenantScope.Create(sql, tenantId, connectionString: db.ConnectionString))
        {
            await using var tx = await app.Database.BeginTransactionAsync();
            await LockPeopleAsync(app, tenantId);
            var backfill = MigratorAsync(db);
            await WaitForTheBackfillToWaitAsync(db, backfill);

            // The application's rename, under the People lock it holds (what AdminEndpoints does). Rollout step (b) runs beside the build
            // before Task 7, which renames a person not converted yet in the plain column only: done here as that build did it.
            Assert.Equal(1, await app.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE platform.[User] SET DisplayName = N'Avery Renamed' WHERE TenantId = {tenantId} AND Id = {id}"));
            await tx.CommitAsync();

            var (exit, output, error) = await backfill;
            Assert.True(exit == 0, output + error);
        }

        var stored = await PersonAsync(db, tenantId, id);
        Assert.Equal("Avery Renamed", stored.DisplayName);
        await AssertConvertedAsync(people, db, tenantId);
    }

    [Fact]
    public async Task An_address_the_application_takes_during_the_backfill_is_reported_and_left_as_it_was()
    {
        var pair = AddressIndexVectors.All.First(v => !v.IndexRefuses
            && PeopleFingerprints.Normalize(v.First) == PeopleFingerprints.Normalize(v.Second));
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        var waiting = await PlainAsync(db, tenantId, pair.First, "Avery Sample");
        var other = await PlainAsync(db, tenantId, "blake.sample@example.com", "Blake Sample");

        Guid taken;
        await using (var app = TenantScope.Create(sql, tenantId, connectionString: db.ConnectionString))
        {
            await using var tx = await app.Database.BeginTransactionAsync();
            await LockPeopleAsync(app, tenantId);
            var backfill = MigratorAsync(db);
            await WaitForTheBackfillToWaitAsync(db, backfill);

            // After the pre-check, the application stores a person whose address the fingerprint calls the same (as the build before Task 7
            // does: both ways; done with plain SQL, because this build writes nothing in the plain columns and step (b) has no defaults).
            taken = PeopleWriter.NewId();
            var values = await people.Writer.EncryptAsync(tenantId, taken, pair.Second, "Casey Sample", default);
            await app.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, CreatedAt, UpdatedAt)
                VALUES ({taken}, {tenantId}, {pair.Second}, N'Casey Sample', N'Invited', {values.EmailEncrypted}, {values.DisplayNameEncrypted},
                        {values.EncryptionKeyId}, {values.EmailFingerprint}, SYSUTCDATETIME(), SYSUTCDATETIME())
                """);
            await tx.CommitAsync();

            var (exit, output, error) = await backfill;
            Assert.Equal(5, exit);
            Assert.Contains(waiting.ToString(), Assert.Single(output.Split('\n'), l => l.Contains("refused by the fingerprint's unique index", StringComparison.Ordinal)),
                StringComparison.Ordinal);
            AssertNoPersonalData(output + error);
            await AssertStepCNotAppliedAsync(db, output, error);
        }

        Assert.True((await PersonAsync(db, tenantId, waiting)).Plain);
        await AssertConvertedAsync(people, db, tenantId, [other, taken]);
    }

    private static Task LockPeopleAsync(PlatformDbContext app, Guid tenantId) =>
        app.Database.ExecuteSqlRawAsync(
            "DECLARE @r int; EXEC @r = sys.sp_getapplock @Resource = {0}, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0; IF @r < 0 THROW 50000, N'not granted', 1;",
            PeopleBackfill.PeopleLockResource(tenantId));

    /// <summary>Waits (bounded) until the backfill is queued for the People lock this test holds, as sys.dm_tran_locks shows it.</summary>
    private static async Task WaitForTheBackfillToWaitAsync(ScratchDatabase db, Task backfill)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            if (backfill.IsCompleted)
                Assert.Fail("The backfill finished without waiting for the People lock: " + (await (Task<(int, string, string)>)backfill));
            var waiting = (int)(await Db.ScalarAsync(db.ConnectionString, """
                SELECT COUNT(*) FROM sys.dm_tran_locks
                WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()
                """))!;
            if (waiting > 0)
                return;
            Assert.True(DateTime.UtcNow < deadline, "The backfill never waited for the People lock.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task Backfill_writes_no_audit_row_and_no_log_line_with_a_name_or_an_address()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 3);
        await PlainAsync(db, tenantId, "avery.sample@example.com", "Avery Sample");
        var before = await PeopleOfAsync(db, tenantId);
        var audit = await AuditRowsAsync(db, tenantId);

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 0, output + error);
        var after = await PeopleOfAsync(db, tenantId);
        Assert.All(after, p => Assert.False(p.Plain));
        Assert.Equal(before.Select(p => (p.Id, p.UpdatedAt)), after.Select(p => (p.Id, p.UpdatedAt)));
        Assert.Equal(audit, await AuditRowsAsync(db, tenantId));
        AssertNoPersonalData(output + error);
        Assert.Contains(tenantId.ToString(), output, StringComparison.Ordinal); // not vacuous: the run did print about this dealership
    }

    // ---------------------------------------------------------------- repairs

    [Fact]
    public async Task A_half_converted_row_and_a_drifted_or_unreadable_one_are_written_again_from_the_plain_values()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        // The converted rows first: they create the dealership's keys (final review A m3: no fingerprint key is created for a dealership whose
        // people already have fingerprints, as the half-converted row below has).
        var drifted = await ConvertedAsync(db, people, tenantId, "blake.sample@example.com", "Blake Sample");
        var half = await PlainAsync(db, tenantId, "avery.sample@example.com", "Avery Sample", RandomNumberGenerator.GetBytes(32));
        await ExecAsTenantAsync(db, tenantId, "UPDATE platform.[User] SET DisplayName = N'Blake Renamed' WHERE Id = @id", ("@id", drifted)); // an older build's rename
        var tampered = await ConvertedAsync(db, people, tenantId, "casey.sample@example.com", "Casey Sample");
        await ExecAsTenantAsync(db, tenantId,
            "UPDATE platform.[User] SET EmailEncrypted = CAST(STUFF(EmailEncrypted, 20, 1, IIF(SUBSTRING(EmailEncrypted, 20, 1) = 0xFF, 0x00, 0xFF)) AS varbinary(max)) WHERE Id = @id", ("@id", tampered));
        var wrongFingerprint = await ConvertedAsync(db, people, tenantId, "drew.sample@example.com", "Drew Sample");
        await ExecAsTenantAsync(db, tenantId, "UPDATE platform.[User] SET EmailFingerprint = @f WHERE Id = @id",
            ("@f", RandomNumberGenerator.GetBytes(32)), ("@id", wrongFingerprint));
        var fine = await ConvertedAsync(db, people, tenantId, "erin.sample@example.com", "Erin Sample");
        var fineBefore = await PersonAsync(db, tenantId, fine);

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.Equal(5, verify.Exit);
        Assert.Contains("Half converted (unreadable to the application): 1.", verify.Output, StringComparison.Ordinal);
        Assert.Contains("Name differs from the plain name: 1.", verify.Output, StringComparison.Ordinal);
        Assert.Contains("Does not decrypt: 1.", verify.Output, StringComparison.Ordinal);
        Assert.Contains("Fingerprint does not match the address: 1.", verify.Output, StringComparison.Ordinal);
        foreach (var id in new[] { half, drifted, tampered, wrongFingerprint })
            Assert.Contains(id.ToString(), verify.Output, StringComparison.Ordinal);
        AssertNoPersonalData(verify.Output);

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("1 converted, 3 repaired", output, StringComparison.Ordinal);
        await AssertConvertedAsync(people, db, tenantId);
        Assert.Equal("Blake Renamed", (await people.Directory.DecryptStoredAsync(tenantId, drifted, (await PersonAsync(db, tenantId, drifted)).EmailEncrypted!,
            (await PersonAsync(db, tenantId, drifted)).DisplayNameEncrypted!, (await PersonAsync(db, tenantId, drifted)).KeyId!, default)).DisplayName);
        Assert.Equal(fineBefore.Version, (await PersonAsync(db, tenantId, fine)).Version);
        Assert.Equal(0, (await MigratorAsync(db, "--verify-people")).Exit);
    }

    // ---------------------------------------------------------------- keys

    /// <summary>
    /// Final review A m3: before step (c), a dealership whose fingerprint key row is lost while some of its people have fingerprints is skipped by
    /// the backfill (exit 5) and gets no new key: a new key would make every existing fingerprint, and every pending invitation, wrong.
    /// </summary>
    [Fact]
    public async Task A_dealership_whose_fingerprint_key_row_is_lost_is_skipped_and_gets_no_new_key()
    {
        await using var db = await DatabaseAsync();
        await using (var people = People(db))
        {
            var tenantId = await TenantAsync(db);
            await ConvertedAsync(db, people, tenantId, "fern.sample@example.com", "Fern Sample");
            await PlainAsync(db, tenantId, "gil.sample@example.com", "Gil Sample");
            await ExecAsTenantAsync(db, tenantId, "DELETE platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", tenantId));

            var (exit, output, error) = await MigratorAsync(db);

            Assert.True(exit == 5, output + error);
            Assert.Contains($"Dealership {tenantId}: skipped, its keys do not unwrap (CryptographicException).", output, StringComparison.Ordinal);
            await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
            Assert.Equal(0, (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t", ("@t", tenantId)))!);
            AssertNoPersonalData(output + error);
        }
    }

    [Fact]
    public async Task Without_a_usable_key_the_migrator_exits_4_and_no_migration_and_no_row_changed()
    {
        await using var db = await DatabaseAsync(beforeColumns: true);
        var tenantId = await TenantAsync(db);
        await PlainAsync(db, tenantId, "avery.sample@example.com", "Avery Sample");
        var pending = await PendingAsync(db);
        Assert.Contains(DatabaseMigrator.PeopleEncryptedColumnsMigration, pending);
        var rows = await ChecksumAsync(db, tenantId);

        // No key-encryption key settings in Production.
        var (exit, output, error) = await MigratorAsync(db, name => name == "DOTNET_ENVIRONMENT" ? "Production" : null);
        Assert.Equal(4, exit);
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated", output, StringComparison.Ordinal);

        // No Unicode normalisation (ICU) in this runtime.
        var noIcu = new StringWriter();
        Assert.Equal(4, await MigratorCli.RunAsync([db.ConnectionString], TestPeople.MigratorEnvironment(), new StringWriter(), noIcu, default, compose: s => s));
        Assert.Contains("Unicode normalisation", noIcu.ToString(), StringComparison.Ordinal);

        // Without settings at all, the migration step itself refuses.
        await Assert.ThrowsAsync<InvalidOperationException>(() => DatabaseMigrator.MigrateAsync(db.ConnectionString));

        Assert.Equal(pending, await PendingAsync(db));
        Assert.Equal(rows, await ChecksumAsync(db, tenantId));
    }

    [Fact]
    public async Task With_the_wrong_key_encryption_key_the_migrator_exits_4_and_creates_no_key()
    {
        await using var db = await DatabaseAsync();
        var otherKek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var keyed = await TenantAsync(db);
        await using (var other = People(db, otherKek))
            await ConvertedAsync(db, other, keyed, "avery.sample@example.com", "Avery Sample");
        var plain = await TenantAsync(db);
        await PlainAsync(db, plain, "blake.sample@example.com", "Blake Sample");
        var rows = (await ChecksumAsync(db, keyed), await ChecksumAsync(db, plain));

        var (exit, _, error) = await MigratorAsync(db);

        Assert.Equal(4, exit);
        Assert.Contains("None of the existing dealership keys unwraps", error, StringComparison.Ordinal);
        Assert.Equal(0, await KeyRowsAsync(db, plain));
        Assert.Equal(rows, (await ChecksumAsync(db, keyed), await ChecksumAsync(db, plain)));
    }

    [Fact]
    public async Task A_dealership_whose_keys_do_not_unwrap_is_skipped_and_the_rest_convert()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var otherKek = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var broken = await TenantAsync(db);
        await using (var other = People(db, otherKek))
            await ConvertedAsync(db, other, broken, "avery.sample@example.com", "Avery Sample");
        var brokenPlain = await PlainAsync(db, broken, "blake.sample@example.com", "Blake Sample");
        var good = await TenantAsync(db);
        await ConvertedAsync(db, people, good, "casey.sample@example.com", "Casey Sample");
        await PlainAsync(db, good, "drew.sample@example.com", "Drew Sample");

        var (exit, output, _) = await MigratorAsync(db);

        Assert.Equal(5, exit);
        Assert.Contains($"{broken} (keys-do-not-unwrap)", output, StringComparison.Ordinal);
        Assert.True((await PersonAsync(db, broken, brokenPlain)).Plain);
        await AssertConvertedAsync(people, db, good);
        Assert.Contains(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.Equal(5, verify.Exit);
        Assert.Contains($"Dealerships whose keys do not unwrap: 1: {broken}.", verify.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_key_encryption_key_lost_mid_run_stops_the_backfill_and_step_c_is_not_applied_until_a_run_finishes_it()
    {
        await using var db = await DatabaseAsync(beforeColumns: true);
        await using var people = People(db);
        // SQL Server orders uniqueidentifier by its last six bytes first: the first dealership is visited first.
        var first = await TenantAsync(db, id: Ordered("0000000000a1"));
        var second = await TenantAsync(db, id: Ordered("0000000000b2"));
        await PlainAsync(db, first, "avery.sample@example.com", "Avery Sample");
        var waiting = await PlainAsync(db, second, "blake.sample@example.com", "Blake Sample");
        var (output, error) = (new StringWriter(), new StringWriter());

        var exit = await MigratorCli.RunAsync([db.ConnectionString], TestPeople.MigratorEnvironment(), output, error, default, compose: null,
            wrapKek: kek => new UnreachableFor(kek, second));

        Assert.Equal(5, exit);
        Assert.Contains("Incomplete, run again", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("1 still not converted", output.ToString(), StringComparison.Ordinal); // Task 6 review m6: never "0" while people remain
        // People data encryption Task 7 (ruling Q2, replacing Task 6 ruling 12 for step (c)): the run stops after the backfill.
        await AssertStepCNotAppliedAsync(db, output.ToString(), error.ToString());
        await AssertConvertedAsync(people, db, first);
        Assert.True((await PersonAsync(db, second, waiting)).Plain);

        var again = await MigratorAsync(db);
        Assert.True(again.Exit == 0, again.Output + again.Error);
        Assert.Contains("Database migrated.", again.Output, StringComparison.Ordinal);
        Assert.Equal(StepDAndLater(), await PendingAsync(db)); // step (c) done; step (d) and every later migration are held back here
        await AssertConvertedAsync(people, db, second);
    }

    private static Guid Ordered(string lastGroup) => Guid.Parse(Guid.NewGuid().ToString("D")[..24] + lastGroup);

    /// <summary>A key-encryption key that is unreachable for one dealership's keys (as a vault that goes away half way through the run).</summary>
    private sealed class UnreachableFor(IKeyEncryptionKeyProvider inner, Guid tenantId) : IKeyEncryptionKeyProvider
    {
        private bool Hit(DataKeyContext context) => context.Scope.Contains(tenantId.ToString("N"), StringComparison.Ordinal);

        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) =>
            Hit(context) ? throw new KeyEncryptionUnavailableException("unreachable (test)") : inner.Wrap(dek, context);

        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) =>
            Hit(context) ? throw new KeyEncryptionUnavailableException("unreachable (test)") : inner.Unwrap(kekId, wrapped, context);
    }

    [Fact]
    public async Task A_database_without_people_migrates_with_no_key_settings()
    {
        await using var db = await DatabaseAsync(beforeColumns: true);
        await TenantAsync(db);

        Assert.Null(await DatabaseMigrator.MigrateAsync(db.ConnectionString));

        Assert.Empty(await PendingAsync(db));
    }

    /// <summary>
    /// Final review B I2: everyone converted but step (c) still to come, and a converted person renamed in the plain column only (an older
    /// build): a run whose key settings cannot be used refuses (exit 4) instead of skipping the drift pass, and applies nothing of step (c).
    /// </summary>
    [Fact]
    public async Task Key_settings_that_cannot_be_used_refuse_step_c_while_people_exist()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        var id = await ConvertedAsync(db, people, tenantId, "avery.sample@example.com", "Avery Sample");
        await ExecAsTenantAsync(db, tenantId, "UPDATE platform.[User] SET DisplayName = N'Avery Renamed' WHERE Id = @id", ("@id", id));
        var before = await PersonAsync(db, tenantId, id);
        var pending = await PendingAsync(db);

        var (exit, output, error) = await MigratorAsync(db, name => name == "DOTNET_ENVIRONMENT" ? "Production" : null);

        Assert.True(exit == 4, output + error);
        Assert.Contains("Refusing to migrate: rollout step (c) of people data encryption makes the encrypted columns the only truth", error, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("drift check skipped", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated.", output, StringComparison.Ordinal);
        Assert.Equal(pending, await PendingAsync(db));
        Assert.Equal(before.Version, (await PersonAsync(db, tenantId, id)).Version);
        AssertNoPersonalData(output + error);

        // With the key, the same run repairs the drifted name before step (c).
        var keyed = await MigratorAsync(db);
        Assert.True(keyed.Exit == 0, keyed.Output + keyed.Error);
        await AssertConvertedAsync(people, db, tenantId);
    }

    /// <summary>With no person at all, key settings that cannot be used only skip the drift check (one line) and the run goes on.</summary>
    [Fact]
    public async Task Key_settings_that_cannot_be_used_with_nobody_at_all_skip_the_drift_check()
    {
        await using var db = await DatabaseAsync();
        await TenantAsync(db);

        var (exit, output, error) = await MigratorAsync(db, name => name == "DOTNET_ENVIRONMENT" ? "Production" : null);

        Assert.True(exit == 0, output + error);
        Assert.Single(output.Split('\n'), l => l.Contains("drift check skipped", StringComparison.Ordinal));
        Assert.Empty(await PendingAsync(db)); // no person: step (d) is not at stake
    }

    // ---------------------------------------------------------------- verify

    [Fact]
    public async Task Verify_reports_a_tampered_row()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 3);
        Assert.Equal(0, (await MigratorAsync(db)).Exit);
        Assert.Equal(0, (await MigratorAsync(db, "--verify-people")).Exit);
        var victim = (await PeopleOfAsync(db, tenantId))[1].Id;
        await ExecAsTenantAsync(db, tenantId,
            "UPDATE platform.[User] SET DisplayNameEncrypted = CAST(STUFF(DisplayNameEncrypted, 20, 1, IIF(SUBSTRING(DisplayNameEncrypted, 20, 1) = 0xFF, 0x00, 0xFF)) AS varbinary(max)) WHERE Id = @id", ("@id", victim));

        var (exit, output, _) = await MigratorAsync(db, "--verify-people");

        Assert.Equal(5, exit);
        Assert.Contains("Does not decrypt: 1.", output, StringComparison.Ordinal);
        Assert.Contains($"Dealership {tenantId}: {victim}.", output, StringComparison.Ordinal);
        Assert.Contains("People verification: FAILED.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_counts_key_rows_whose_dealership_does_not_exist_and_reads_a_database_before_the_columns()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 2);
        Assert.Equal(0, (await MigratorAsync(db)).Exit);
        var gone = Guid.NewGuid(); // a dealership whose creation failed after its key was made
        await ExecAsTenantAsync(db, gone, """
            INSERT platform.TenantDataKey (Id, TenantId, KeyId, WrappedKey, KekId, ActivatedAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, N'dek-20261201000000-00000000', 0x00, N'local', SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME())
            """, ("@t", gone));

        var (exit, output, _) = await MigratorAsync(db, "--verify-people");

        Assert.True(exit == 0, output);
        Assert.Contains("1 data keys, 0 fingerprint keys", output, StringComparison.Ordinal);
        Assert.DoesNotContain(gone.ToString(), output, StringComparison.Ordinal);

        await using var old = await DatabaseAsync(beforeColumns: true);
        var oldTenant = await TenantAsync(old);
        await PlainAsync(old, oldTenant, "avery.sample@example.com", "Avery Sample");
        var verify = await MigratorAsync(old, "--verify-people");
        Assert.Equal(5, verify.Exit);
        Assert.Contains("do not exist yet: 1 people in 1 dealerships are not converted", verify.Output, StringComparison.Ordinal);
    }

    /// <summary>Task 6 review m1: <c>--verify-people</c> reads only: no key row is created, no person row is written (row versions equal).</summary>
    [Fact]
    public async Task Verify_creates_no_key_and_writes_no_row()
    {
        await using var db = await DatabaseAsync();
        await using var people = People(db);
        var plainOnly = await TenantAsync(db);
        await ManyPlainAsync(db, plainOnly, 2);
        var converted = await TenantAsync(db);
        await ConvertedAsync(db, people, converted, "avery.sample@example.com", "Avery Sample");
        await ConvertedAsync(db, people, converted, "blake.sample@example.com", "Blake Sample");
        var keysBefore = (await KeyRowsAsync(db, plainOnly), await KeyRowsAsync(db, converted));
        var rowsBefore = (await PeopleOfAsync(db, plainOnly)).Concat(await PeopleOfAsync(db, converted)).Select(p => (p.Id, p.Version)).ToList();
        Assert.Equal((0, 2), keysBefore);

        var (exit, output, error) = await MigratorAsync(db, "--verify-people");

        Assert.True(exit == 5, output + error); // two people not converted
        Assert.Contains("People: 4 in 2 dealerships; 2 converted, 2 not converted", output, StringComparison.Ordinal);
        Assert.Equal(keysBefore, (await KeyRowsAsync(db, plainOnly), await KeyRowsAsync(db, converted)));
        Assert.Equal(rowsBefore, (await PeopleOfAsync(db, plainOnly)).Concat(await PeopleOfAsync(db, converted)).Select(p => (p.Id, p.Version)).ToList());
    }

    // ---------------------------------------------------------------- Task 6 review I1: an exception is printed without its message

    /// <summary>An exception message that quotes an address, as a SQL Server duplicate-key message does.</summary>
    private const string LeakyMessage = "Refused for blair.sample@example.com";

    /// <summary>A key-encryption key whose every call fails with an exception that is not a key failure and quotes an address.</summary>
    private sealed class LeakyKek : IKeyEncryptionKeyProvider
    {
        public WrappedDataKey Wrap(byte[] dek, DataKeyContext context) => throw new InvalidOperationException(LeakyMessage);
        public byte[] Unwrap(string kekId, byte[] wrapped, DataKeyContext context) => throw new InvalidOperationException(LeakyMessage);
    }

    [Fact]
    public async Task Describe_prints_types_and_sql_error_numbers_never_a_message()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var duplicate = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => Db.ExecAsync(conn, """
            CREATE TABLE #addresses (Address nvarchar(320) NOT NULL);
            CREATE UNIQUE INDEX UX_Addresses ON #addresses (Address);
            INSERT #addresses (Address) VALUES (N'blair.sample@example.com');
            INSERT #addresses (Address) VALUES (N'blair.sample@example.com');
            """));
        Assert.Contains("blair.sample@example.com", duplicate.Message, StringComparison.Ordinal); // the message does quote the value

        var text = MigratorCli.Describe(new InvalidOperationException(LeakyMessage, duplicate));

        Assert.Contains("System.InvalidOperationException <- Microsoft.Data.SqlClient.SqlException (SQL error 2601", text, StringComparison.Ordinal);
        AssertNoPersonalData(text);
    }

    [Fact]
    public async Task An_exception_out_of_the_migration_exits_6_and_prints_no_message()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 2);
        var (output, error) = (new StringWriter(), new StringWriter());

        var exit = await MigratorCli.RunAsync([db.ConnectionString], TestPeople.MigratorEnvironment(), output, error, default, compose: null,
            wrapKek: _ => new LeakyKek());

        Assert.Equal(6, exit);
        Assert.Contains("Migration failed: System.InvalidOperationException", error.ToString(), StringComparison.Ordinal);
        AssertNoPersonalData(output.ToString() + error);
    }

    [Fact]
    public async Task An_exception_out_of_verify_exits_6_and_prints_no_message()
    {
        await using var db = await DatabaseAsync();
        var tenantId = await TenantAsync(db);
        await ManyPlainAsync(db, tenantId, 2);
        Assert.Equal(0, (await MigratorAsync(db)).Exit); // the dealership now has keys, which verify unwraps
        var (output, error) = (new StringWriter(), new StringWriter());

        var exit = await MigratorCli.RunAsync([db.ConnectionString, "--verify-people"], TestPeople.MigratorEnvironment(), output, error, default,
            compose: null, wrapKek: _ => new LeakyKek());

        Assert.Equal(6, exit);
        Assert.Contains("--verify-people failed: System.InvalidOperationException", error.ToString(), StringComparison.Ordinal);
        AssertNoPersonalData(output.ToString() + error);
    }

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// People data encryption Task 7 (ruling Q2): an incomplete backfill stops the run before rollout step (c); it says so and migrates
    /// nothing further (the platform's step (c) migration and every account migration after the backfill are still pending).
    /// </summary>
    private static async Task AssertStepCNotAppliedAsync(ScratchDatabase db, string output, string error)
    {
        Assert.Contains("Rollout step (c) of people data encryption was not applied", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated.", output, StringComparison.Ordinal);
        Assert.Contains(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));
        Assert.Equal(1, (int)(await Db.ScalarAsync(db.ConnectionString,
            "SELECT COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull')"))!);
    }

    /// <summary>
    /// Rollout step (d) and every platform migration after it, in order: what a run that holds step (d) back leaves pending (final review B M4).
    /// CRM daily work Task 5 added the first later migration (<c>ConversationRooftopIndex</c>).
    /// </summary>
    internal static List<string> StepDAndLater()
    {
        using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer("Server=unused").Options, new NullTenantContext());
        var all = context.Database.GetMigrations().ToList();
        var stepD = all.IndexOf(DatabaseMigrator.PeoplePlaintextRemovedMigration);
        Assert.True(stepD > 0);
        return [.. all.Skip(stepD)];
    }

    internal static async Task<List<string>> PendingAsync(ScratchDatabase db)
    {
        await using var context = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options, new NullTenantContext());
        return (await context.Database.GetPendingMigrationsAsync()).ToList();
    }

    private static async Task<int> ChecksumAsync(ScratchDatabase db, Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(conn, "SELECT ISNULL(CHECKSUM_AGG(BINARY_CHECKSUM(*)), 0) FROM platform.[User] WHERE TenantId = @t", ("@t", tenantId)))!;
    }
}
