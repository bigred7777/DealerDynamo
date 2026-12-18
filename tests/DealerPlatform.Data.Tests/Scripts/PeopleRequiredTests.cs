using System.Data;
using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Identity;
using DealerPlatform.Migrator;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using static DealerPlatform.Data.Tests.Scripts.PeopleUpgradeTests;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// People data encryption Task 7, rollout step (c): the people columns become required behind a guard that visits every dealership (50160),
/// invitations get their person's fingerprint, the old procedures refuse (50162), and after the switch the migrator does no people work.
/// Upgrade tests run on databases of their own, restored from the Task 6 templates (<see cref="PeopleUpgradeTests"/>) and seeded by plain SQL;
/// schema checks run on the shared test database.
/// </summary>
[Collection("sql")]
public sealed class PeopleRequiredTests(SqlServerFixture sql)
{
    private const string IdentityInviteFingerprintMigration = "20261214152831_IdentityInviteFingerprint";
    private const string IdentityInviteFingerprintRequiredMigration = "20261217232906_IdentityInviteFingerprintRequired";

    private static PlatformDbContext Platform(ScratchDatabase db) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options, new NullTenantContext());

    private static AccountsDbContext Accounts(ScratchDatabase db) =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(db.ConnectionString).Options);

    /// <summary>The platform chain alone, to step (c), through EF (no backfill first: the guard is what is tested).</summary>
    private static async Task MigratePlatformAsync(ScratchDatabase db)
    {
        await using var context = Platform(db);
        await context.GetService<IMigrator>().MigrateAsync(DatabaseMigrator.PeopleEncryptedRequiredMigration);
    }

    private static async Task<int> AllowsNullAsync(ScratchDatabase db) =>
        (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull')"))!;

    private static async Task<bool> PlainIndexExistsAsync(ScratchDatabase db) =>
        (int)(await Db.ScalarAsync(db.ConnectionString,
            "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID(N'platform.[User]') AND name = N'IX_User_TenantId_Email'"))! == 1;

    // ---------------------------------------------------------------- the guard

    [Fact]
    public async Task The_guard_refuses_when_one_person_of_one_dealership_is_not_converted_and_changes_nothing()
    {
        await using var db = await DatabaseAsync(sql);
        await using var people = People(db);
        var first = await TenantAsync(db);
        await ConvertedAsync(db, people, first, "avery.sample@example.com", "Avery Sample");
        await ConvertedAsync(db, people, first, "blake.sample@example.com", "Blake Sample");
        var second = await TenantAsync(db);
        await ConvertedAsync(db, people, second, "casey.sample@example.com", "Casey Sample");
        var straggler = await PlainAsync(db, second, "drew.sample@example.com", "Drew Sample");

        var e = await Assert.ThrowsAsync<SqlException>(() => MigratePlatformAsync(db));

        Assert.Equal(50160, e.Number);
        Assert.Contains("1 person(s) in 1 dealership(s) are not converted", e.Message, StringComparison.Ordinal);
        foreach (var id in new[] { first, second, straggler })
            Assert.DoesNotContain(id.ToString(), e.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoPersonalData(e.Message);
        Assert.Contains(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));
        Assert.Equal(1, await AllowsNullAsync(db));
        Assert.True(await PlainIndexExistsAsync(db));
    }

    /// <summary>Ruling Q4: an empty ciphertext or key id counts as not converted (NOT NULL alone would let it through).</summary>
    [Theory]
    [InlineData("EncryptionKeyId = N''")]
    [InlineData("EmailEncrypted = 0x")]
    [InlineData("DisplayNameEncrypted = 0x")]
    public async Task The_guard_refuses_a_person_with_an_empty_key_id_or_an_empty_ciphertext(string emptied)
    {
        await using var db = await DatabaseAsync(sql);
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        await ConvertedAsync(db, people, tenantId, "avery.sample@example.com", "Avery Sample");
        var broken = await ConvertedAsync(db, people, tenantId, "blake.sample@example.com", "Blake Sample");
        await ExecAsTenantAsync(db, tenantId, $"UPDATE platform.[User] SET {emptied} WHERE Id = @id", ("@id", broken));

        var e = await Assert.ThrowsAsync<SqlException>(() => MigratePlatformAsync(db));

        Assert.Equal(50160, e.Number);
        Assert.Equal(1, await AllowsNullAsync(db));
    }

    [Fact]
    public async Task The_guard_passes_when_all_are_converted()
    {
        await using var db = await DatabaseAsync(sql);
        await using var people = People(db);
        foreach (var n in new[] { "avery", "blake" })
        {
            var tenantId = await TenantAsync(db);
            await ConvertedAsync(db, people, tenantId, $"{n}.sample@example.com", "Some Sample");
        }

        await MigratePlatformAsync(db);

        Assert.DoesNotContain(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));
        Assert.Equal(0, await AllowsNullAsync(db));
        Assert.False(await PlainIndexExistsAsync(db));
    }

    // ---------------------------------------------------------------- the whole upgrade

    /// <summary>
    /// From before step (a), plain people only, to step (c) in one migrator run; every person reads through the directory; the result has the
    /// schema, routines and permissions of a fresh database.
    /// </summary>
    [Fact]
    public async Task A_whole_upgrade_from_plain_people_reaches_this_schema_in_one_migrator_run()
    {
        await using var db = await DatabaseAsync(sql, beforeColumns: true);
        await using var people = People(db);
        var first = await TenantAsync(db);
        await ManyPlainAsync(db, first, 3);
        var second = await TenantAsync(db, "Closed");
        await PlainAsync(db, second, "avery.sample@example.com", "Avery Sample");

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("Database migrated.", output, StringComparison.Ordinal);
        Assert.Empty(await PendingAsync(db));
        await using (var accounts = Accounts(db))
            Assert.Empty(await accounts.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await AllowsNullAsync(db));

        var names = new List<string>();
        foreach (var tenantId in new[] { first, second })
        {
            await using var context = TenantScope.Create(sql, tenantId, connectionString: db.ConnectionString);
            var all = await people.Directory.AllAsync(context, default);
            Assert.All(all, p => Assert.True(p.Readable, p.Id.ToString()));
            names.AddRange(all.Select(p => p.DisplayName));
        }

        Assert.Equal(["Avery Sample", "Person 1", "Person 2", "Person 3"], names.Order(StringComparer.Ordinal));

        await using var fresh = await ScratchDatabase.CreateAsync(sql, "PeopleFresh");
        await DatabaseMigrator.MigrateAsync(fresh.ConnectionString);
        Assert.Equal(await SchemaSnapshot.TakeAsync(fresh.ConnectionString), await SchemaSnapshot.TakeAsync(db.ConnectionString));
    }

    /// <summary>
    /// Ruling Q2: a backfill that leaves anyone unconverted stops the run before step (c), with exit 5 and the people summary; the platform's
    /// step (c) migration and every account migration are still pending. The guard is never reached.
    /// </summary>
    [Fact]
    public async Task An_incomplete_backfill_stops_the_migrator_before_step_c_with_exit_5()
    {
        await using var db = await DatabaseAsync(sql, beforeColumns: true);
        var tenantId = await TenantAsync(db);
        await PlainAsync(db, tenantId, "avery.sample@example.com", "Avery Sample");
        var blank = await PlainAsync(db, tenantId, "   ", "Blake Sample"); // an address with no fingerprint: never converted

        var (exit, output, error) = await MigratorAsync(db);

        Assert.Equal(5, exit);
        Assert.Contains("1 still not converted", output, StringComparison.Ordinal);
        Assert.Contains("Rollout step (c) of people data encryption was not applied", error, StringComparison.Ordinal);
        Assert.DoesNotContain("50160", output + error, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated.", output, StringComparison.Ordinal);
        Assert.Contains(blank.ToString(), output, StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
        Assert.Contains(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));
        await using (var accounts = Accounts(db))
            Assert.Contains(IdentityInviteFingerprintRequiredMigration, await accounts.Database.GetPendingMigrationsAsync());
        Assert.Equal(1, await AllowsNullAsync(db));
    }

    // ---------------------------------------------------------------- invitations

    /// <summary>The platform chain at step (c), the account chain just before the invitation fill (raw invitations seeded in between).</summary>
    private static async Task<ScratchDatabase> BeforeTheInvitationFillAsync(SqlServerFixture sql, Func<ScratchDatabase, MigratorPeople, Task> seedPeople)
    {
        var db = await DatabaseAsync(sql);
        await using var people = People(db);
        await seedPeople(db, people);
        await MigratePlatformAsync(db);
        await using var accounts = Accounts(db);
        await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintMigration);
        return db;
    }

    /// <summary>An invitation as a build before Task 7 left it (plain address, a fingerprint or none), inserted with plain SQL.</summary>
    private static async Task<Guid> InviteAsync(ScratchDatabase db, Guid tenantId, Guid userId, string email, bool used = false, byte[]? fingerprint = null)
    {
        var id = Guid.NewGuid();
        await Db.ExecAsync(db.ConnectionString, """
            INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, Email, EmailFingerprint, ExpiresAt, UsedAt, CreatedAt)
            VALUES (@id, @h, @t, @u, @e, @f, DATEADD(DAY, 7, SYSUTCDATETIME()), @used, SYSUTCDATETIME());
            """, ("@id", id), ("@h", RandomNumberGenerator.GetBytes(32)), ("@t", tenantId), ("@u", userId), ("@e", email),
            ("@f", (object?)fingerprint ?? System.Data.SqlTypes.SqlBinary.Null), ("@used", used ? DateTime.UtcNow : System.Data.SqlTypes.SqlDateTime.Null));
        return id;
    }

    private static async Task<Dictionary<Guid, byte[]?>> InvitationsAsync(ScratchDatabase db) =>
        (await Db.QueryAsync(db.ConnectionString, "SELECT Id, EmailFingerprint FROM [identity].Invite"))
        .ToDictionary(r => (Guid)r[0]!, r => (byte[]?)r[1]);

    [Fact]
    public async Task Invitations_get_their_persons_fingerprint_and_orphans_are_removed()
    {
        Guid a = default, b = default, avery = default, blake = default;
        await using var db = await BeforeTheInvitationFillAsync(sql, async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
            b = await TenantAsync(scratch);
            blake = await ConvertedAsync(scratch, people, b, "blake.sample@example.com", "Blake Sample");
        });
        var fingerprintOf = new Dictionary<Guid, byte[]>
        {
            [avery] = (await PersonAsync(db, a, avery)).Fingerprint!,
            [blake] = (await PersonAsync(db, b, blake)).Fingerprint!,
        };
        var matching = await InviteAsync(db, a, avery, "avery.sample@example.com");
        var used = await InviteAsync(db, a, avery, "avery.old@example.com", used: true);
        var moved = await InviteAsync(db, a, avery, "avery.old@example.com");
        var orphan = await InviteAsync(db, a, Guid.NewGuid(), "gone.sample@example.com");
        var usedOrphan = await InviteAsync(db, a, Guid.NewGuid(), "gone.sample@example.com", used: true);
        var elsewhere = await InviteAsync(db, b, blake, "blake.sample@example.com"); // the second dealership is visited too
        var already = await InviteAsync(db, b, blake, "blake.sample@example.com", fingerprint: fingerprintOf[blake]);
        // Task 7 review m3: the comparison is the address column's (case-insensitive), as acceptance compared until step (c).
        var otherCase = await InviteAsync(db, a, avery, "AVERY.Sample@Example.com");

        await using (var accounts = Accounts(db))
            await accounts.Database.MigrateAsync();

        var after = await InvitationsAsync(db);
        Assert.Equal(new[] { already, elsewhere, matching, otherCase, used }.Order(), after.Keys.Order());
        Assert.Equal(fingerprintOf[avery], after[matching]);
        Assert.Equal(fingerprintOf[avery], after[otherCase]);
        Assert.Equal(fingerprintOf[avery], after[used]);
        Assert.Equal(fingerprintOf[blake], after[elsewhere]);
        Assert.Equal(fingerprintOf[blake], after[already]);
        Assert.DoesNotContain(moved, after.Keys);
        Assert.DoesNotContain(orphan, after.Keys);
        Assert.DoesNotContain(usedOrphan, after.Keys);
        Assert.Equal(0, (int)(await Db.ScalarAsync(db.ConnectionString,
            "SELECT COLUMNPROPERTY(OBJECT_ID(N'[identity].Invite'), N'EmailFingerprint', 'AllowsNull')"))!);
    }

    /// <summary>
    /// Task 7 review m3: 012 deletes an orphaned invitation only in a dealership whose people the session sees. A dealership with no person at
    /// all keeps its orphans, so the NOT NULL step refuses and nothing is deleted (a session that sees nobody must never empty a dealership).
    /// </summary>
    [Fact]
    public async Task Orphans_of_a_dealership_without_people_are_kept_and_the_invitation_fill_refuses()
    {
        Guid a = default, avery = default;
        await using var db = await BeforeTheInvitationFillAsync(sql, async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
        });
        var empty = await TenantAsync(db);
        var matching = await InviteAsync(db, a, avery, "avery.sample@example.com");
        var orphan = await InviteAsync(db, empty, Guid.NewGuid(), "gone.sample@example.com");
        var usedOrphan = await InviteAsync(db, empty, Guid.NewGuid(), "gone.sample@example.com", used: true);

        await using (var accounts = Accounts(db))
            Assert.Equal(515, (await Assert.ThrowsAsync<SqlException>(() => accounts.Database.MigrateAsync())).Number);

        var after = await InvitationsAsync(db);
        Assert.Equal(new[] { matching, orphan, usedOrphan }.Order(), after.Keys.Order());
        Assert.Null(after[matching]); // the whole migration rolled back, the fill included
        await using (var accounts = Accounts(db))
            Assert.Contains(IdentityInviteFingerprintRequiredMigration, await accounts.Database.GetPendingMigrationsAsync());
    }

    /// <summary>
    /// Task 7 review I1: invitations step (c) could never resolve (of no dealership; orphans of a dealership with no people) stop the migrator
    /// before anything changes, with exit 5 and counts only: the platform half is never committed without the account half.
    /// </summary>
    [Fact]
    public async Task Invitations_step_c_cannot_resolve_stop_the_migrator_before_anything_with_exit_5()
    {
        await using var db = await DatabaseAsync(sql);
        await using (var accounts = Accounts(db))
            await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintMigration);
        await using var people = People(db);
        var a = await TenantAsync(db);
        var avery = await ConvertedAsync(db, people, a, "avery.sample@example.com", "Avery Sample");
        var empty = await TenantAsync(db);
        await InviteAsync(db, a, avery, "avery.sample@example.com");
        var nowhere = Guid.NewGuid();
        await InviteAsync(db, nowhere, Guid.NewGuid(), "nowhere.sample@example.com");
        await InviteAsync(db, empty, Guid.NewGuid(), "gone.sample@example.com");
        await InviteAsync(db, empty, Guid.NewGuid(), "gone.sample@example.com", used: true);
        var before = await InvitationsAsync(db);
        var pending = await PendingAsync(db);

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 5, output + error);
        Assert.Contains("3 invitation(s) can never be matched to a person (1 of no existing dealership, 2 of a person who no longer exists in a dealership that has no people)",
            error, StringComparison.Ordinal);
        Assert.Contains("Nothing was changed.", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated.", output, StringComparison.Ordinal);
        foreach (var id in new[] { a, empty, nowhere })
            Assert.DoesNotContain(id.ToString(), output + error, StringComparison.OrdinalIgnoreCase);
        AssertNoPersonalData(output + error);
        Assert.Equal(pending, await PendingAsync(db));
        await using (var accounts = Accounts(db))
            Assert.Contains(IdentityInviteFingerprintRequiredMigration, await accounts.Database.GetPendingMigrationsAsync());
        Assert.Equal(before, await InvitationsAsync(db));
        Assert.Equal(1, await AllowsNullAsync(db));
    }

    /// <summary>
    /// Task 7 review m2 (Task 8 ruling Q10): the counts 012 prints reach the migrator's output (EF Core discards PRINT); nothing else does.
    /// </summary>
    [Fact]
    public async Task The_invitation_fill_counts_are_printed()
    {
        await using var db = await DatabaseAsync(sql);
        await using (var accounts = Accounts(db))
            await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintMigration);
        await using var people = People(db);
        var a = await TenantAsync(db);
        var avery = await ConvertedAsync(db, people, a, "avery.sample@example.com", "Avery Sample");
        await InviteAsync(db, a, avery, "avery.sample@example.com");
        await InviteAsync(db, a, avery, "avery.old@example.com");
        await InviteAsync(db, a, Guid.NewGuid(), "gone.sample@example.com");

        var (exit, output, error) = await MigratorAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("Invitations: 1 given their person's fingerprint, 1 void (address changed) and 1 orphaned deleted.", output, StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
    }

    /// <summary>
    /// Task 7 review m1: migrating down past step (c) would build the unique plain index again over people who share the empty plain address
    /// (everyone created after the switch): Down refuses first (50161, counts only) and changes nothing.
    /// </summary>
    [Fact]
    public async Task Migrating_down_past_step_c_refuses_when_people_share_a_plain_address()
    {
        await using var db = await DatabaseAsync(sql);
        await using var people = People(db);
        var a = await TenantAsync(db);
        var avery = await ConvertedAsync(db, people, a, "avery.sample@example.com", "Avery Sample");
        var blake = await ConvertedAsync(db, people, a, "blake.sample@example.com", "Blake Sample");
        await MigratePlatformAsync(db);
        await ExecAsTenantAsync(db, a, "UPDATE platform.[User] SET Email = N'' WHERE Id IN (@a, @b)", ("@a", avery), ("@b", blake));

        await using (var context = Platform(db))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => context.GetService<IMigrator>().MigrateAsync(DatabaseMigrator.PeopleEncryptedColumnsMigration));
            Assert.Equal(50161, e.Number);
            Assert.Contains("2 person(s) in 1 dealership(s) share a plain address", e.Message, StringComparison.Ordinal);
            AssertNoPersonalData(e.Message);
        }

        Assert.DoesNotContain(DatabaseMigrator.PeopleEncryptedRequiredMigration, await PendingAsync(db));
        Assert.Equal(0, await AllowsNullAsync(db));
        Assert.False(await PlainIndexExistsAsync(db));
    }

    /// <summary>
    /// An invitation written before step (a) (by the old procedure: plain address, no fingerprint; inserted as it wrote it, since that procedure
    /// now refuses) for a plain person survives the whole upgrade in one run and is then accepted on the fingerprint of the account's address.
    /// </summary>
    [Fact]
    public async Task An_invitation_created_before_step_a_is_accepted_after_step_c()
    {
        await using var db = await DatabaseAsync(sql, beforeColumns: true);
        await using (var accounts = Accounts(db))
            await accounts.GetService<IMigrator>().MigrateAsync("20261214023533_IdentityTwoFactorReset"); // the account chain before step (a)
        var tenantId = await TenantAsync(db);
        const string address = "avery.sample@example.com";
        var person = PeopleWriter.NewId();
        await ExecAsTenantAsync(db, tenantId, """
            INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, CreatedAt, UpdatedAt)
            VALUES (@id, @t, @e, N'Avery Sample', N'Invited', '2026-12-01', '2026-12-01')
            """, ("@id", person), ("@t", tenantId), ("@e", address));
        await Db.ExecAsync(db.ConnectionString, """
            INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, Email, ExpiresAt, UsedAt, CreatedAt)
            VALUES (NEWID(), @h, @t, @u, @e, DATEADD(DAY, 7, SYSUTCDATETIME()), NULL, SYSUTCDATETIME());
            """, ("@h", RandomNumberGenerator.GetBytes(32)), ("@t", tenantId), ("@u", person), ("@e", address));

        var (exit, output, error) = await MigratorAsync(db);
        Assert.True(exit == 0, output + error);

        await using var people = People(db);
        var inviteId = (Guid)(await Db.ScalarAsync(db.ConnectionString, "SELECT Id FROM [identity].Invite WHERE UserId = @u", ("@u", person)))!;
        var account = Guid.NewGuid();
        await Db.ExecAsync(db.ConnectionString, """
            INSERT [identity].Account (Id, IsPlatformOperator, CreatedAt, EmailConfirmed, PhoneNumberConfirmed, TwoFactorEnabled, LockoutEnabled, AccessFailedCount)
            VALUES (@id, 0, SYSUTCDATETIME(), 0, 0, 0, 0, 0);
            """, ("@id", account));
        var fingerprint = await people.Fingerprints.TryOfAsync(tenantId, " AVERY.Sample@example.com ", default); // as an account may spell it
        await using (var conn = await Db.OpenAsync(db.ConnectionString))
            await Db.ExecAsync(conn, "EXEC platform.usp_AcceptInviteLinkV2 @InviteId = @i, @AccountId = @a, @EmailFingerprint = @f",
                ("@i", inviteId), ("@a", account), ("@f", fingerprint!));

        await using var check = await Db.OpenAsync(db.ConnectionString, tenantId);
        var row = (await Db.QueryAsync(check, "SELECT Status, IdentityProviderSubject FROM platform.[User] WHERE Id = @id", ("@id", person))).Single();
        Assert.Equal("Active", row[0]);
        Assert.Equal(account.ToString("D").ToLowerInvariant(), row[1]);
    }

    // ---------------------------------------------------------------- the old procedures and the schema (shared test database)

    [Fact]
    public async Task The_superseded_procedures_refuse_with_50162_and_change_nothing()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(sql, "Old procs " + Guid.NewGuid().ToString("N")[..8]);
        var person = await TestPeople.AddAsync(sql, tenantId, $"old.{Guid.NewGuid():N}@example.com", "Old Sample");
        var invitations = (int)(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COUNT(*) FROM [identity].Invite"))!;
        var tenants = (int)(await Db.ScalarAsync(sql.PlatformConnectionString, "SELECT COUNT(*) FROM platform.Tenant"))!;

        await using (var app = await Db.OpenAsync(sql.AppConnectionString, tenantId))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(app,
                "DECLARE @raw VARBINARY(32); EXEC [identity].usp_CreateInvite @UserId = @u, @RawToken = @raw OUTPUT;", ("@u", person)));
            Assert.Equal(50162, e.Number);
        }

        await using (var identity = await Db.OpenAsync(sql.IdentityConnectionString))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(identity,
                "EXEC platform.usp_AcceptInviteLink @InviteId = @i, @AccountId = @i", ("@i", Guid.NewGuid())));
            Assert.Equal(50162, e.Number);
        }

        await using (var platform = await Db.OpenAsync(sql.PlatformConnectionString))
        {
            await using var cmd = new SqlCommand("platform.usp_CreateTenant", platform) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.AddWithValue("@Name", "Old " + Guid.NewGuid().ToString("N")[..8]);
            cmd.Parameters.AddWithValue("@PlanCode", "crm");
            cmd.Parameters.AddWithValue("@RooftopName", "Main");
            cmd.Parameters.AddWithValue("@DealerCode", "OLD");
            cmd.Parameters.AddWithValue("@TimeZone", "UTC");
            cmd.Parameters.AddWithValue("@AdminEmail", "old.admin@example.com");
            cmd.Parameters.AddWithValue("@AdminDisplayName", "Old Admin");
            cmd.Parameters.Add(new SqlParameter("@TenantId", SqlDbType.UniqueIdentifier) { Direction = ParameterDirection.Output });
            cmd.Parameters.Add(new SqlParameter("@InviteToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output });
            var e = await Assert.ThrowsAsync<SqlException>(() => cmd.ExecuteNonQueryAsync());
            Assert.Equal(50162, e.Number);
        }

        Assert.Equal(invitations, (int)(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COUNT(*) FROM [identity].Invite"))!);
        Assert.Equal(tenants, (int)(await Db.ScalarAsync(sql.PlatformConnectionString, "SELECT COUNT(*) FROM platform.Tenant"))!);
        // The grants stayed as they were.
        var grants = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT USER_NAME(grantee_principal_id) + N' ' + OBJECT_SCHEMA_NAME(major_id) + N'.' + OBJECT_NAME(major_id) FROM sys.database_permissions
                WHERE class = 1 AND permission_name = N'EXECUTE' AND state = 'G'
                  AND major_id IN (OBJECT_ID(N'[identity].usp_CreateInvite'), OBJECT_ID(N'platform.usp_AcceptInviteLink'), OBJECT_ID(N'platform.usp_CreateTenant'))
                """)).Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["dp_app identity.usp_CreateInvite", "dp_identity platform.usp_AcceptInviteLink", "dp_platform identity.usp_CreateInvite",
            "dp_platform platform.usp_CreateTenant"], grants);
    }

    [Fact]
    public async Task Two_people_with_empty_plain_addresses_coexist()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(sql, "Empty plain " + Guid.NewGuid().ToString("N")[..8]);
        var first = await TestPeople.AddAsync(sql, tenantId, $"first.{Guid.NewGuid():N}@example.com", "First Sample");
        var second = await TestPeople.AddAsync(sql, tenantId, $"second.{Guid.NewGuid():N}@example.com", "Second Sample");

        await using var conn = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(conn, "SELECT Email, DisplayName FROM platform.[User] WHERE Id IN (@a, @b)", ("@a", first), ("@b", second));
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal(("", ""), ((string)r[0]!, (string)r[1]!)));
    }

    /// <summary>Ruling Q5: no default fills a required people column (EF scaffolds one); only the plain columns have one (<c>N''</c>).</summary>
    [Fact]
    public async Task The_required_people_columns_have_no_default_and_refuse_null()
    {
        var columns = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT OBJECT_SCHEMA_NAME(c.object_id) + N'.' + OBJECT_NAME(c.object_id) + N'.' + c.name, c.is_nullable,
                       ISNULL(OBJECT_NAME(c.default_object_id), N''), ISNULL(OBJECT_DEFINITION(c.default_object_id), N'')
                FROM sys.columns c
                WHERE (c.object_id = OBJECT_ID(N'platform.[User]') AND c.name IN (N'Email', N'DisplayName', N'EmailEncrypted', N'DisplayNameEncrypted', N'EncryptionKeyId', N'EmailFingerprint'))
                   OR (c.object_id = OBJECT_ID(N'[identity].Invite') AND c.name IN (N'Email', N'EmailFingerprint'))
                ORDER BY 1
                """)).Select(r => $"{r[0]} nullable={r[1]} {r[2]} {r[3]}".TrimEnd()).ToList();
        Assert.Equal(
        [
            "identity.Invite.Email nullable=False DF_Invite_Email (N'')",
            "identity.Invite.EmailFingerprint nullable=False",
            "platform.User.DisplayName nullable=False DF_User_DisplayName (N'')",
            "platform.User.DisplayNameEncrypted nullable=False",
            "platform.User.Email nullable=False DF_User_Email (N'')",
            "platform.User.EmailEncrypted nullable=False",
            "platform.User.EmailFingerprint nullable=False",
            "platform.User.EncryptionKeyId nullable=False",
        ], columns);
    }

    // ---------------------------------------------------------------- after the switch

    /// <summary>
    /// Ruling Q1: once step (c) is applied the migrator does no people work (no key needed), and verify never compares with the plain columns:
    /// a person created after the switch (empty plain columns) and one renamed after it (stale plain name) are clean.
    /// </summary>
    [Fact]
    public async Task After_step_c_the_migrator_reads_no_person_and_verify_compares_no_plain_column()
    {
        await using var db = await DatabaseAsync(sql);
        await using var people = People(db);
        var tenantId = await TenantAsync(db);
        var renamed = await ConvertedAsync(db, people, tenantId, "avery.sample@example.com", "Avery Sample");
        Assert.Equal(0, (await MigratorAsync(db)).Exit);

        await using (var app = TenantScope.Create(sql, tenantId, connectionString: db.ConnectionString))
        {
            app.Add(await people.Writer.NewAsync(tenantId, "blake.sample@example.com", "Blake Sample", UserStatus.Invited, default));
            var person = await app.Set<User>().SingleAsync(u => u.Id == renamed);
            Assert.True(await people.Writer.RenameAsync(app, person, "Avery Renamed", default));
            await app.SaveChangesAsync();
        }

        Assert.Equal("Avery Sample", (await PersonAsync(db, tenantId, renamed)).DisplayName); // the plain name is stale by design
        var versions = (await PeopleOfAsync(db, tenantId)).Select(p => (p.Id, p.Version)).ToList();

        // No key settings at all: nothing about people is needed.
        var (output, error) = (new StringWriter(), new StringWriter());
        var exit = await MigratorCli.RunAsync([db.ConnectionString], name => name == "DOTNET_ENVIRONMENT" ? "Production" : null, output, error);
        Assert.True(exit == 0, output + error.ToString());
        Assert.DoesNotContain("People", output.ToString(), StringComparison.Ordinal);
        var withKey = await MigratorAsync(db);
        Assert.True(withKey.Exit == 0, withKey.Output + withKey.Error);
        Assert.DoesNotContain("People", withKey.Output, StringComparison.Ordinal);
        Assert.Equal(versions, (await PeopleOfAsync(db, tenantId)).Select(p => (p.Id, p.Version)).ToList());

        var verify = await MigratorAsync(db, "--verify-people");
        Assert.True(verify.Exit == 0, verify.Output + verify.Error);
        Assert.Contains("People: 2 in 1 dealerships; 2 converted", verify.Output, StringComparison.Ordinal);
        Assert.Contains("Rollout step (c) is applied: decrypted values are not compared with the plain columns.", verify.Output, StringComparison.Ordinal);
        Assert.Contains("People verification: clean.", verify.Output, StringComparison.Ordinal);
        AssertNoPersonalData(verify.Output);
    }
}
