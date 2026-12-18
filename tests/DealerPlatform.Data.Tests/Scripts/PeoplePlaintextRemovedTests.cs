using System.Text;
using System.Text.Json;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Migrations;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Identity;
using DealerPlatform.Migrator;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using static DealerPlatform.Data.Tests.Scripts.PeopleUpgradeTests;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// People data encryption Task 8, rollout step (d): the plain columns of <c>platform.User</c> and <c>identity.Invite</c> are dropped, the old
/// change-log rows of a person hold markers (<c>013_people_audit_rewrite.sql</c>), the tables are rebuilt; the migrator applies it only in a
/// run that starts at step (c), after verifying every person (rulings Q1 to Q3, Q6 of 17 Dec 2026). Each test has a database of its own,
/// restored from the Task 6 template, brought to step (c) by the migrator with step (d) held back (internal seam, ruling Q5), and seeded with
/// raw SQL (made-up example.com values; old audit rows written as the interceptor wrote them before people data encryption).
/// </summary>
[Collection("sql")]
public sealed class PeoplePlaintextRemovedTests(SqlServerFixture sql)
{
    private const string IdentityInviteFingerprintMigration = "20261214152831_IdentityInviteFingerprint";
    private static readonly string[] Markers = [AuditSettings.SetMarker, AuditSettings.ChangedMarker, AuditSettings.ClearedMarker];

    // ---------------------------------------------------------------- set-up

    /// <summary>A database at rollout step (c), as the migrator leaves it, after <paramref name="seed"/> ran on step (b).</summary>
    private async Task<ScratchDatabase> AtStepCAsync(Func<ScratchDatabase, MigratorPeople, Task> seed)
    {
        var db = await DatabaseAsync(sql);
        await using (var people = People(db))
            await seed(db, people);
        var (exit, output, error) = await MigratorAsync(db); // step (d) held back by the seam
        Assert.True(exit == 0, output + error);
        Assert.Equal(0, await AllowsNullAsync(db));
        Assert.True(await PlainColumnExistsAsync(db));
        return db;
    }

    private static async Task<int> AllowsNullAsync(ScratchDatabase db) =>
        (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT COLUMNPROPERTY(OBJECT_ID(N'platform.[User]'), N'EmailFingerprint', 'AllowsNull')"))!;

    private static async Task<bool> PlainColumnExistsAsync(ScratchDatabase db) =>
        await Db.ScalarAsync(db.ConnectionString, "SELECT COL_LENGTH(N'platform.User', N'Email')") is not null;

    /// <summary>The JSON the audit interceptor writes for <paramref name="values"/> (same serializer options: markers come out escaped).</summary>
    private static string? Json(Dictionary<string, object?>? values) => values is null ? null : JsonSerializer.Serialize(values, AuditSettings.Json);

    /// <summary>An audit row as an older build wrote it, inserted with the dealership in SESSION_CONTEXT.</summary>
    private static async Task<Guid> AuditAsync(ScratchDatabase db, Guid tenantId, string entityType, Guid entityId, string action,
        Dictionary<string, object?>? before, Dictionary<string, object?>? after)
    {
        var id = Guid.NewGuid();
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        await Db.ExecAsync(conn, """
            INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
            VALUES (@id, @t, @type, @entity, @action, @before, @after, NULL, NULL, '2026-12-01', '2026-12-01', '2026-12-01', NULL, NULL);
            """, ("@id", id), ("@t", tenantId), ("@type", entityType), ("@entity", entityId), ("@action", action),
            ("@before", (object?)Json(before) ?? DBNull.Value), ("@after", (object?)Json(after) ?? DBNull.Value));
        return id;
    }

    private sealed record AuditRow(Guid Id, string? Before, string? After, string Version);

    /// <summary>Every audit row of the dealership.</summary>
    private static async Task<Dictionary<Guid, AuditRow>> AuditRowsAsync(ScratchDatabase db, Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (await Db.QueryAsync(conn, "SELECT Id, BeforeJson, AfterJson, RowVersion FROM platform.AuditLog WHERE TenantId = @t", ("@t", tenantId)))
            .Select(r => new AuditRow((Guid)r[0]!, (string?)r[1], (string?)r[2], Convert.ToHexString((byte[])r[3]!)))
            .ToDictionary(r => r.Id);
    }

    /// <summary>A key's value, decoded (null when JSON null; the key itself missing is "(missing)").</summary>
    private static string? Value(string? json, string key)
    {
        if (json is null)
            return "(missing)";
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty(key, out var value))
            return "(missing)";
        return value.ValueKind == JsonValueKind.Null ? null : value.ToString();
    }

    /// <summary>
    /// How many audit rows of the dealership hold <paramref name="text"/>: in their raw JSON text, or in a decoded value (OPENJSON), so an escaped
    /// value (non-ASCII, "+") is found too.
    /// </summary>
    private static async Task<int> AuditRowsHoldingAsync(ScratchDatabase db, Guid tenantId, string text)
    {
        await using var conn = await Db.OpenAsync(db.ConnectionString, tenantId);
        return (int)(await Db.ScalarAsync(conn, """
            SELECT COUNT(*) FROM platform.AuditLog a
            WHERE a.TenantId = @t
              AND (a.BeforeJson LIKE @p OR a.AfterJson LIKE @p
                   OR EXISTS (SELECT 1 FROM OPENJSON(a.BeforeJson) j WHERE j.[value] LIKE @p)
                   OR EXISTS (SELECT 1 FROM OPENJSON(a.AfterJson) j WHERE j.[value] LIKE @p))
            """, ("@t", tenantId), ("@p", "%" + text + "%")))!;
    }

    private static PlatformDbContext Platform(ScratchDatabase db) =>
        new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(db.ConnectionString).Options, new NullTenantContext());

    private static AccountsDbContext Accounts(ScratchDatabase db) =>
        new(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(db.ConnectionString).Options);

    private const string Address = "avery+old.sample@example.com";
    private const string Name = "\u00C4very Sample"; // escaped by the serializer as \u00C4
    private const string Subject = "subject-avery-0001";
    private const string Address2 = "blake.sample@example.com";
    private const string Name2 = "Blake Sample";
    private const string Subject2 = "subject-blake-0002";

    // ---------------------------------------------------------------- the rewrite

    [Fact]
    public async Task Old_person_audit_rows_hold_markers_after_the_migration()
    {
        Guid a = default, b = default, avery = default, blake = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.now.sample@example.com", "Avery Now");
            b = await TenantAsync(scratch);
            blake = await ConvertedAsync(scratch, people, b, "blake.now.sample@example.com", "Blake Now");
        });
        var insert = await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null,
            new() { ["Email"] = Address, ["DisplayName"] = Name, ["Status"] = "Invited", ["IdentityProviderSubject"] = null });
        var renamed = await AuditAsync(db, a, "User", avery, AuditSettings.Update,
            new() { ["Email"] = Address, ["DisplayName"] = Name }, new() { ["Email"] = "avery.new@example.com", ["DisplayName"] = "Avery Renamed" });
        var unlinked = await AuditAsync(db, a, "User", avery, AuditSettings.Update,
            new() { ["IdentityProviderSubject"] = Subject }, new() { ["IdentityProviderSubject"] = null });
        var linked = await AuditAsync(db, a, "User", avery, AuditSettings.Update,
            new() { ["IdentityProviderSubject"] = null, ["Status"] = "Invited" }, new() { ["IdentityProviderSubject"] = Subject, ["Status"] = "Active" });
        var deleted = await AuditAsync(db, b, "User", blake, AuditSettings.Delete,
            new() { ["Email"] = Address2, ["DisplayName"] = Name2, ["IdentityProviderSubject"] = Subject2 }, null);
        var softDeleted = await AuditAsync(db, b, "User", blake, AuditSettings.SoftDelete,
            new() { ["Email"] = Address2, ["IsDeleted"] = false }, new() { ["Email"] = Address2, ["IsDeleted"] = true });
        foreach (var (tenant, text) in new[] { (a, "avery+old"), (a, Name), (a, Subject), (b, "blake.sample"), (b, Subject2) })
            Assert.True(await AuditRowsHoldingAsync(db, tenant, text) > 0, text); // the search sees the values before

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("change-log rows given markers: 4 for Email, 3 for DisplayName, 3 for IdentityProviderSubject.", output, StringComparison.Ordinal);
        Assert.Contains("People verification: clean.", output, StringComparison.Ordinal);
        Assert.Contains("Database migrated.", output, StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
        Assert.False(await PlainColumnExistsAsync(db));

        var rowsA = await AuditRowsAsync(db, a);
        var rowsB = await AuditRowsAsync(db, b);
        void Expect(AuditRow row, string key, string? before, string? after)
        {
            Assert.Equal(before, Value(row.Before, key));
            Assert.Equal(after, Value(row.After, key));
        }

        Expect(rowsA[insert], "Email", "(missing)", "<set>");
        Expect(rowsA[insert], "DisplayName", "(missing)", "<set>");
        Expect(rowsA[insert], "IdentityProviderSubject", "(missing)", null); // a JSON null stays null
        Expect(rowsA[insert], "Status", "(missing)", "Invited");
        Expect(rowsA[renamed], "Email", "<changed>", "<changed>");
        Expect(rowsA[renamed], "DisplayName", "<changed>", "<changed>");
        Expect(rowsA[unlinked], "IdentityProviderSubject", "<cleared>", "<cleared>");
        Expect(rowsA[linked], "IdentityProviderSubject", "<set>", "<set>");
        Expect(rowsA[linked], "Status", "Invited", "Active");
        Expect(rowsB[deleted], "Email", "<set>", "(missing)");
        Expect(rowsB[deleted], "DisplayName", "<set>", "(missing)");
        Expect(rowsB[deleted], "IdentityProviderSubject", "<set>", "(missing)");
        Expect(rowsB[softDeleted], "Email", "<changed>", "<changed>"); // the interceptor writes a soft delete as an update (ruling Q8)
        Expect(rowsB[softDeleted], "IsDeleted", "False", "True");

        foreach (var tenant in new[] { a, b })
            foreach (var text in new[] { "avery+old", "avery.new", "Avery Renamed", Name, Subject, "blake.sample", Name2, Subject2, "example.com", "@" })
                Assert.True(await AuditRowsHoldingAsync(db, tenant, text) == 0, $"{text} still in {tenant}");
    }

    [Fact]
    public async Task Rows_of_other_entities_and_other_keys_are_untouched()
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.now.sample@example.com", "Avery Now");
        });
        await AuditAsync(db, a, "Customer", Guid.NewGuid(), AuditSettings.Update,
            new() { ["Email"] = "customer.sample@example.com" }, new() { ["Email"] = "customer.new@example.com" });
        await AuditAsync(db, a, "User", avery, AuditSettings.Update, new() { ["Status"] = "Invited" }, new() { ["Status"] = "Active" });
        await AuditAsync(db, a, "User", avery, "People:Invited", null, new() { ["Before"] = null, ["After"] = Array.Empty<object>(), ["Administrator"] = true });
        await AuditAsync(db, a, "User", avery, "Ops:ResendInvite", null, new() { ["Operator"] = "operator-subject-0001" });
        await AuditAsync(db, a, "Tenant", a, "Ops:CreateTenant", null, new() { ["Name"] = "Upgrade Sample", ["AdminUserId"] = avery });
        var before = await AuditRowsAsync(db, a);
        Assert.Equal(5, before.Count);

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("change-log rows given markers: 0 for Email, 0 for DisplayName, 0 for IdentityProviderSubject.", output, StringComparison.Ordinal);
        Assert.Equal(before, await AuditRowsAsync(db, a)); // text and row version
    }

    [Fact]
    public async Task Rows_already_holding_markers_are_unchanged()
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.now.sample@example.com", "Avery Now");
        });
        // As the application writes them since people data encryption Task 2 (escaped: "\u003Cset\u003E"), and as the rewrite writes them.
        var escaped = await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null,
            new() { ["Email"] = "<set>", ["DisplayName"] = "<set>", ["IdentityProviderSubject"] = null });
        Assert.Contains("\\u003Cset\\u003E", (await AuditRowsAsync(db, a))[escaped].After, StringComparison.Ordinal);
        var rename = await AuditAsync(db, a, "User", avery, AuditSettings.Update, new() { ["DisplayName"] = "<changed>" }, new() { ["DisplayName"] = "<changed>" });
        var unlink = await AuditAsync(db, a, "User", avery, AuditSettings.Update,
            new() { ["IdentityProviderSubject"] = "<cleared>" }, new() { ["IdentityProviderSubject"] = "<cleared>" });
        var old = await AuditAsync(db, a, "User", avery, AuditSettings.Delete, new() { ["Email"] = Address, ["DisplayName"] = Name }, null);
        var raw = await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null, new() { ["Email"] = "x" });
        await using (var conn = await Db.OpenAsync(db.ConnectionString, a))
            await Db.ExecAsync(conn, "UPDATE platform.AuditLog SET AfterJson = N'{\"Email\":\"<set>\",\"DisplayName\":\"<set>\"}' WHERE Id = @id", ("@id", raw));
        var markersBefore = await AuditRowsAsync(db, a);

        var (exit, output, error) = await MigratorWithStepDAsync(db);
        Assert.True(exit == 0, output + error);
        var afterMigration = await AuditRowsAsync(db, a);
        foreach (var id in new[] { escaped, raw, rename, unlink })
            Assert.Equal(markersBefore[id], afterMigration[id]);
        Assert.NotEqual(markersBefore[old], afterMigration[old]);

        // The script run again by hand, batch by batch: nothing changes, not even a row version.
        foreach (var batch in DealerPlatform.Data.Sql.SqlScripts.GetBatches("013_people_audit_rewrite"))
            await Db.ExecAsync(db.ConnectionString, batch);
        Assert.Equal(afterMigration, await AuditRowsAsync(db, a));
    }

    // ---------------------------------------------------------------- the columns and the pages

    [Fact]
    public async Task The_plain_columns_are_gone_and_people_still_read()
    {
        Guid a = default, avery = default, blake = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
            blake = await ConvertedAsync(scratch, people, a, "blake.sample@example.com", "Blake Sample");
        });
        var invitations = (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT COUNT(*) FROM [identity].Invite"))!;

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        var columns = (await Db.QueryAsync(db.ConnectionString, """
            SELECT OBJECT_SCHEMA_NAME(c.object_id) + N'.' + OBJECT_NAME(c.object_id) + N'.' + c.name FROM sys.columns c
            WHERE c.object_id IN (OBJECT_ID(N'platform.[User]'), OBJECT_ID(N'[identity].Invite')) AND c.name IN (N'Email', N'DisplayName')
            UNION ALL SELECT name FROM sys.default_constraints WHERE name IN (N'DF_User_Email', N'DF_User_DisplayName', N'DF_Invite_Email')
            """)).Select(r => (string)r[0]!).ToList();
        Assert.Empty(columns);
        Assert.Equal(invitations, (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT COUNT(*) FROM [identity].Invite"))!);
        await using var people = People(db);
        await using var context = TenantScope.Create(sql, a, connectionString: db.ConnectionString);
        var all = await people.Directory.AllAsync(context, default);
        Assert.Equal(["Avery Sample", "Blake Sample"], all.Select(p => p.DisplayName).Order(StringComparer.Ordinal));
        Assert.All(all, p => Assert.True(p.Readable));
        Assert.Equal(avery, await people.Directory.FindByAddressAsync(context, a, "AVERY.sample@example.com", default));
        Assert.NotEqual(Guid.Empty, blake);
        await using (var accounts = Accounts(db))
            Assert.Equal(invitations, await accounts.Invites.CountAsync()); // the model reads the table without the column

        var verify = await MigratorAsDeployedAsync(db, TestPeople.MigratorEnvironment(), "--verify-people");
        Assert.True(verify.Exit == 0, verify.Output + verify.Error);
        Assert.Contains("Rollout step (d) is applied: the plain columns are gone.", verify.Output, StringComparison.Ordinal);
        Assert.False(await PeopleBackfill.IsNeededAsync(db.ConnectionString, default));
    }

    /// <summary>
    /// Every page allocated to the three tables, dumped with DBCC PAGE: the dropped and rewritten values are not in any of them after the
    /// migration (the rebuilds). Before it, the same search finds them, so it cannot pass by seeing nothing. Allocated pages only: free pages
    /// of the file are not scrubbed (documented).
    /// </summary>
    [Fact]
    public async Task Dropped_values_are_not_left_in_the_tables_pages()
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "paged.avery.sample@example.com", "Paged Avery Sample");
        });
        await Db.ExecAsync(db.ConnectionString, """
            INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, Email, EmailFingerprint, ExpiresAt, UsedAt, CreatedAt)
            SELECT NEWID(), CRYPT_GEN_RANDOM(32), @t, @u, N'paged.invite.sample@example.com', 0x00, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME()
            """, ("@t", a), ("@u", avery));
        await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null, new() { ["Email"] = "paged.audit.sample@example.com", ["DisplayName"] = "Paged Audit Sample" });

        Assert.True(await PagesHoldingAsync(db, "platform.[User]", "paged.avery.sample") > 0);
        Assert.True(await PagesHoldingAsync(db, "platform.[User]", "Paged Avery Sample") > 0);
        Assert.True(await PagesHoldingAsync(db, "[identity].Invite", "paged.invite.sample") > 0);
        Assert.True(await PagesHoldingAsync(db, "platform.AuditLog", "paged.audit.sample") > 0);

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("People data encryption step (d): platform.User rebuilt online.", output, StringComparison.Ordinal);
        Assert.Contains("People audit rewrite: 0 change-log row(s) belong to no dealership in platform.Tenant and were not checked.", output,
            StringComparison.Ordinal);
        Assert.Contains("People data encryption step (d): platform.AuditLog rebuilt online.", output, StringComparison.Ordinal);
        Assert.Contains("People data encryption step (d): identity.Invite rebuilt online.", output, StringComparison.Ordinal);
        Assert.Equal(0, await PagesHoldingAsync(db, "platform.[User]", "paged.avery.sample"));
        Assert.Equal(0, await PagesHoldingAsync(db, "platform.[User]", "Paged Avery Sample"));
        Assert.Equal(0, await PagesHoldingAsync(db, "[identity].Invite", "paged.invite.sample"));
        Assert.Equal(0, await PagesHoldingAsync(db, "platform.AuditLog", "paged.audit.sample"));
        Assert.Equal(0, await PagesHoldingAsync(db, "platform.AuditLog", "Paged Audit Sample"));
    }

    private static readonly System.Text.RegularExpressions.Regex DumpLine = new(@"^[0-9A-Fa-f]{16}:\s+(?:([0-9A-Fa-f]{8})\s){1,5}");

    /// <summary>How many allocated pages of <paramref name="table"/> hold the UTF-16 bytes of <paramref name="text"/> (DBCC PAGE, sysadmin only).</summary>
    private static async Task<int> PagesHoldingAsync(ScratchDatabase db, string table, string text)
    {
        var needle = Convert.ToHexString(Encoding.Unicode.GetBytes(text));
        await using var conn = await Db.OpenAsync(db.ConnectionString);
        var pages = (await Db.QueryAsync(conn, """
            SELECT allocated_page_file_id, allocated_page_page_id
            FROM sys.dm_db_database_page_allocations(DB_ID(), OBJECT_ID(@table), NULL, NULL, 'DETAILED')
            WHERE is_allocated = 1 AND page_type IS NOT NULL
            """, ("@table", table))).Select(r => (File: Convert.ToInt32(r[0]), Page: Convert.ToInt64(r[1]))).ToList();
        Assert.NotEmpty(pages);
        var holding = 0;
        foreach (var (file, page) in pages)
        {
            // Option 2: the page as a memory dump. Each dump line is an address, a colon, up to five groups of eight hex digits, then the bytes as text.
            var dump = new StringBuilder();
            foreach (var row in await Db.QueryAsync(conn, $"DBCC PAGE (N'{db.Name}', {file}, {page}, 2) WITH TABLERESULTS, NO_INFOMSGS"))
                foreach (var cell in row.OfType<string>())
                    foreach (System.Text.RegularExpressions.Match line in DumpLine.Matches(cell))
                        foreach (System.Text.RegularExpressions.Capture group in line.Groups[1].Captures)
                            dump.Append(group.Value);
            if (dump.ToString().Contains(needle, StringComparison.OrdinalIgnoreCase))
                holding++;
        }

        return holding;
    }

    [Fact]
    public async Task Create_tenant_v2_has_no_plain_parameter()
    {
        var parameters = (await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT name FROM sys.parameters WHERE object_id = OBJECT_ID(N'platform.usp_CreateTenantV2')")).Select(r => (string)r[0]!).ToList();
        Assert.Contains("@AdminEmailEncrypted", parameters);
        Assert.DoesNotContain("@AdminEmail", parameters);
        Assert.DoesNotContain("@AdminDisplayName", parameters);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(sql.AdminConnectionString, """
            DECLARE @t varbinary(32);
            EXEC platform.usp_CreateTenantV2 @TenantId = NULL, @AdminUserId = NULL, @Name = NULL, @PlanCode = NULL, @RooftopName = NULL, @DealerCode = NULL,
                @TimeZone = NULL, @AdminEmailEncrypted = NULL, @AdminDisplayNameEncrypted = NULL, @AdminEncryptionKeyId = NULL, @AdminEmailFingerprint = NULL,
                @InviteToken = @t OUTPUT, @AdminEmail = N'old.admin@example.com';
            """));
        Assert.Equal(8144, e.Number); // too many arguments: the procedure takes no such parameter
    }

    [Fact]
    public async Task IsNeeded_is_false_once_the_plain_column_is_gone()
    {
        Assert.Null(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COL_LENGTH(N'platform.User', N'Email')"));
        Assert.False(await PeopleBackfill.IsNeededAsync(sql.AdminConnectionString, default));
    }

    [Fact]
    public async Task A_fresh_database_and_an_upgraded_one_have_the_same_schema_routines_and_permissions()
    {
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            var a = await TenantAsync(scratch);
            await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
        });
        var (exit, output, error) = await MigratorWithStepDAsync(db);
        Assert.True(exit == 0, output + error);
        Assert.Empty(await PendingAsync(db));

        await using var fresh = await ScratchDatabase.CreateAsync(sql, "PeopleFreshD");
        await DatabaseMigrator.MigrateAsync(fresh.ConnectionString);
        Assert.Equal(await SchemaSnapshot.TakeAsync(fresh.ConnectionString), await SchemaSnapshot.TakeAsync(db.ConnectionString));
        Assert.Equal(await SchemaSnapshot.TakeAsync(sql.AdminConnectionString), await SchemaSnapshot.TakeAsync(db.ConnectionString));
    }

    // ---------------------------------------------------------------- the guard

    /// <summary>Ruling Q2: a run that applies step (c) holds step (d) back (one line, exit 0); the next run applies it.</summary>
    [Fact]
    public async Task A_run_that_applies_step_c_holds_step_d_back()
    {
        await using var db = await DatabaseAsync(sql);
        var a = await TenantAsync(db);
        await PlainAsync(db, a, "avery.sample@example.com", "Avery Sample");

        var first = await MigratorWithStepDAsync(db);

        Assert.True(first.Exit == 0, first.Output + first.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: true, stepCCompleteAtStart: false), first.Output, StringComparison.Ordinal);
        Assert.Contains("Database migrated.", first.Output, StringComparison.Ordinal);
        Assert.Equal(0, await AllowsNullAsync(db));
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal([DatabaseMigrator.PeoplePlaintextRemovedMigration], await PendingAsync(db));
        await using (var accounts = Accounts(db))
            Assert.Equal(["20261218033246_IdentityInvitePlaintextRemoved"], await accounts.Database.GetPendingMigrationsAsync());
        AssertNoPersonalData(first.Output + first.Error);

        var second = await MigratorWithStepDAsync(db);

        Assert.True(second.Exit == 0, second.Output + second.Error);
        Assert.DoesNotContain("was not applied", second.Output, StringComparison.Ordinal);
        Assert.Contains("People verification: clean.", second.Output, StringComparison.Ordinal);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
        AssertNoPersonalData(second.Output + second.Error);
    }

    [Fact]
    public async Task Step_d_refuses_without_a_usable_key_and_changes_nothing()
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
        });
        await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null, new() { ["Email"] = Address });
        var audit = await AuditRowsAsync(db, a);
        var pending = await PendingAsync(db);

        var noSettings = await MigratorWithStepDAsync(db, name => name == "DOTNET_ENVIRONMENT" ? "Production" : null);
        var (noIcuOutput, noIcuError) = (new StringWriter(), new StringWriter());
        var noIcuExit = await MigratorCli.RunAsync([db.ConnectionString, DatabaseMigrator.RemovePlainPeopleSwitch], TestPeople.MigratorEnvironment(), noIcuOutput, noIcuError, default, compose: text => text);
        var noIcu = (Exit: noIcuExit, Output: noIcuOutput.ToString(), Error: noIcuError.ToString());

        foreach (var run in new[] { noSettings, noIcu })
        {
            Assert.True(run.Exit == 4, run.Output + run.Error);
            Assert.Contains("Refusing to migrate: rollout step (d) of people data encryption removes the plain name and address columns for good",
                run.Error, StringComparison.Ordinal);
            Assert.Contains("Nothing was changed.", run.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("Database migrated.", run.Output, StringComparison.Ordinal);
            AssertNoPersonalData(run.Output + run.Error);
        }

        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(pending, await PendingAsync(db));
        Assert.Equal(audit, await AuditRowsAsync(db, a));
    }

    [Fact]
    public async Task Step_d_refuses_when_verify_is_not_clean_and_changes_nothing()
    {
        Guid a = default, avery = default, blake = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
            blake = await ConvertedAsync(scratch, people, a, "blake.sample@example.com", "Blake Sample");
        });
        var original = (await PersonAsync(db, a, blake)).EmailEncrypted!;
        await ExecAsTenantAsync(db, a,
            "UPDATE platform.[User] SET EmailEncrypted = CAST(STUFF(EmailEncrypted, 20, 1, IIF(SUBSTRING(EmailEncrypted, 20, 1) = 0xFF, 0x00, 0xFF)) AS varbinary(max)) WHERE Id = @id",
            ("@id", blake));
        var pending = await PendingAsync(db);

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 5, output + error);
        Assert.Contains($"Does not decrypt: 1.", output, StringComparison.Ordinal);
        Assert.Contains($"Dealership {a}: {blake}.", output, StringComparison.Ordinal);
        Assert.Contains("Rollout step (d) of people data encryption was not applied: the people verification found problems (listed above). Nothing was changed.",
            error, StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(pending, await PendingAsync(db));

        await ExecAsTenantAsync(db, a, "UPDATE platform.[User] SET EmailEncrypted = @e WHERE Id = @id", ("@e", original), ("@id", blake));
        var again = await MigratorWithStepDAsync(db);
        Assert.True(again.Exit == 0, again.Output + again.Error);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.NotEqual(Guid.Empty, avery);
    }

    /// <summary>
    /// Ruling Q3, final review (ruling Q7): a database collation other than the recorded one is a warning only: it neither fails the verification
    /// nor blocks step (d), before step (c) or after it. Everything else the verification finds does both, people of a dealership missing from
    /// platform.Tenant included (final review B M1).
    /// </summary>
    [Fact]
    public void The_step_d_gate_ignores_the_collation_and_nothing_else()
    {
        var ready = new PeopleBackfill.Verification { DatabaseCollation = "Latin1_General_100_CI_AS", EmailCollation = "(not compared)", StepCApplied = true };
        Assert.True(ready.StepDReady);
        Assert.True(ready.Clean);
        Assert.True(ready.CollationDiffers);
        var beforeStepC = new PeopleBackfill.Verification { DatabaseCollation = PeopleBackfill.ExpectedCollation, EmailCollation = "Latin1_General_100_CS_AS" };
        Assert.True(beforeStepC.Clean);
        Assert.True(beforeStepC.CollationDiffers);
        Assert.False(new PeopleBackfill.Verification { DatabaseCollation = PeopleBackfill.ExpectedCollation, EmailCollation = PeopleBackfill.ExpectedCollation }.CollationDiffers);
        var one = new[] { new PeopleBackfill.Collision(Guid.NewGuid(), Guid.NewGuid()) };
        foreach (var notReady in new[]
                 {
                     ready with { Unconverted = one }, ready with { HalfConverted = one }, ready with { Unreadable = one },
                     ready with { FingerprintMismatch = one }, ready with { Collisions = one }, ready with { Unconvertible = one },
                     ready with { KeysDoNotUnwrap = [Guid.NewGuid()] }, ready with { ColumnsMissing = true },
                     ready with { OutsideEveryDealership = 1 },
                 })
        {
            Assert.False(notReady.StepDReady);
            Assert.False(notReady.Clean);
        }
    }

    /// <summary>Ruling Q1: the drop refuses (50163) unless the account migration whose 012 compares the plain addresses has run.</summary>
    [Fact]
    public async Task Step_d_refuses_before_the_invitation_fill()
    {
        await using var db = await DatabaseAsync(sql);
        await using (var people = People(db))
            await ConvertedAsync(db, people, await TenantAsync(db), "avery.sample@example.com", "Avery Sample");
        await using (var accounts = Accounts(db))
            await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintMigration);

        await using (var context = Platform(db))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => context.Database.MigrateAsync());
            Assert.Equal(50163, e.Number);
        }

        Assert.Equal(0, await AllowsNullAsync(db)); // step (c) of the platform chain went through, step (d) did not
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal([DatabaseMigrator.PeoplePlaintextRemovedMigration], await PendingAsync(db));
    }

    /// <summary>The conversion guard 011 still runs first: an empty key id (which NOT NULL lets through) refuses step (d) with 50160.</summary>
    [Fact]
    public async Task The_guard_still_refuses_an_empty_key_id()
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
        });
        await ExecAsTenantAsync(db, a, "UPDATE platform.[User] SET EncryptionKeyId = N'' WHERE Id = @id", ("@id", avery));

        await using (var context = Platform(db))
            Assert.Equal(50160, (await Assert.ThrowsAsync<SqlException>(() => context.Database.MigrateAsync())).Number);

        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal([DatabaseMigrator.PeoplePlaintextRemovedMigration], await PendingAsync(db));
    }

    /// <summary>
    /// Task 8 review I1: step (c) is three pieces committed one after the other. A run that starts when only the platform half is applied
    /// (the run that applied it died before the account half) is a run that applies step (c): it completes it and holds step (d) back.
    /// </summary>
    [Fact]
    public async Task A_run_that_finds_step_c_half_applied_completes_it_and_holds_step_d_back()
    {
        await using var db = await DatabaseAsync(sql);
        await using (var people = People(db))
            await ConvertedAsync(db, people, await TenantAsync(db), "avery.sample@example.com", "Avery Sample");
        await using (var accounts = Accounts(db))
            await accounts.GetService<IMigrator>().MigrateAsync(IdentityInviteFingerprintMigration);
        await using (var platform = Platform(db))
            await platform.GetService<IMigrator>().MigrateAsync(DatabaseMigrator.PeopleEncryptedRequiredMigration);
        Assert.Equal(0, await AllowsNullAsync(db)); // the platform half of step (c) is in place, the account half is not

        var first = await MigratorWithStepDAsync(db);

        Assert.True(first.Exit == 0, first.Output + first.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: true, stepCCompleteAtStart: false), first.Output, StringComparison.Ordinal);
        Assert.Contains("Invitations: ", first.Output, StringComparison.Ordinal); // the account half ran in this run
        Assert.DoesNotContain("People audit rewrite", first.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal([DatabaseMigrator.PeoplePlaintextRemovedMigration], await PendingAsync(db));
        await using (var accounts = Accounts(db))
            Assert.Equal(["20261218033246_IdentityInvitePlaintextRemoved"], await accounts.Database.GetPendingMigrationsAsync());
        Assert.Equal(50162, await SupersededProbeAsync(db));
        AssertNoPersonalData(first.Output + first.Error);

        var second = await MigratorWithStepDAsync(db);

        Assert.True(second.Exit == 0, second.Output + second.Error);
        Assert.DoesNotContain("was not applied", second.Output, StringComparison.Ordinal);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
    }

    /// <summary>
    /// Task 8 review I1: both chains at step (c) but the repeatables of that run not in place (here the superseded procedure given back an older
    /// body that does not refuse): the run re-applies the repeatables and holds step (d) back; the next run applies it.
    /// </summary>
    [Fact]
    public async Task A_run_that_finds_the_superseded_procedure_not_refusing_holds_step_d_back()
    {
        await using var db = await AtStepCAsync(async (scratch, people) =>
            await ConvertedAsync(scratch, people, await TenantAsync(scratch), "avery.sample@example.com", "Avery Sample"));
        await Db.ExecAsync(db.ConnectionString, """
            CREATE OR ALTER PROCEDURE [identity].usp_CreateInvite
                @UserId   UNIQUEIDENTIFIER,
                @RawToken VARBINARY(32) OUTPUT
            AS
            BEGIN
                SET NOCOUNT ON;
                SET @RawToken = NULL;
            END
            """);
        Assert.Equal(0, await SupersededProbeAsync(db));

        var first = await MigratorWithStepDAsync(db);

        Assert.True(first.Exit == 0, first.Output + first.Error);
        Assert.Contains(DatabaseMigrator.HeldBackLine(switchGiven: true, stepCCompleteAtStart: false), first.Output, StringComparison.Ordinal);
        Assert.True(await PlainColumnExistsAsync(db));
        Assert.Equal(50162, await SupersededProbeAsync(db)); // the run's repeatables are in place again

        var second = await MigratorWithStepDAsync(db);

        Assert.True(second.Exit == 0, second.Output + second.Error);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
    }

    /// <summary>The start-up check's probe of the superseded procedure, run as the admin login: the error number it raised (0 for none).</summary>
    private static async Task<int> SupersededProbeAsync(ScratchDatabase db) =>
        (int)(await Db.QueryAsync(db.ConnectionString, DealerPlatform.Security.People.PeopleSchemaStartupCheck.SupersededProcedureProbe)).Single()[0]!;

    /// <summary>Task 8 review m2: the invitation's step (d) refuses (50164) while platform.User still has its plain address; nothing is dropped.</summary>
    [Fact]
    public async Task The_invitation_drop_refuses_while_the_platform_plain_column_exists()
    {
        await using var db = await AtStepCAsync(async (scratch, people) =>
            await ConvertedAsync(scratch, people, await TenantAsync(scratch), "avery.sample@example.com", "Avery Sample"));

        await using (var accounts = Accounts(db))
            Assert.Equal(50164, (await Assert.ThrowsAsync<SqlException>(() => accounts.Database.MigrateAsync())).Number);

        Assert.NotNull(await Db.ScalarAsync(db.ConnectionString, "SELECT COL_LENGTH(N'identity.Invite', N'Email')"));
        Assert.NotNull(await Db.ScalarAsync(db.ConnectionString, "SELECT OBJECT_ID(N'[identity].DF_Invite_Email', N'D')"));
        await using (var accounts = Accounts(db))
            Assert.Equal(["20261218033246_IdentityInvitePlaintextRemoved"], await accounts.Database.GetPendingMigrationsAsync());
        Assert.True(await PlainColumnExistsAsync(db));
    }

    /// <summary>
    /// Task 8 review m3: the drop waits for its lock at most 3 s per attempt and tries again. A reader holding a lock on platform.User past the
    /// first attempt (seen waiting, then held longer than one timeout) does not fail the run.
    /// </summary>
    [Fact]
    public async Task The_drop_outlasts_a_reader_holding_the_table_for_longer_than_one_attempt()
    {
        await using var db = await AtStepCAsync(async (scratch, people) =>
            await ConvertedAsync(scratch, people, await TenantAsync(scratch), "avery.sample@example.com", "Avery Sample"));
        await using var reader = await Db.OpenAsync(db.ConnectionString);
        await using var hold = (SqlTransaction)await reader.BeginTransactionAsync();
        await using (var take = new SqlCommand("SELECT COUNT(*) FROM platform.[User] WITH (TABLOCK, HOLDLOCK);", reader, hold))
            await take.ExecuteScalarAsync();

        // The table's id is read now: OBJECT_ID itself would wait behind the drop's pending lock.
        var table = (int)(await Db.ScalarAsync(db.ConnectionString, "SELECT OBJECT_ID(N'platform.[User]')"))!;
        var run = MigratorWithStepDAsync(db);
        // Wait until the drop is seen waiting for its schema-modification lock, then hold one timeout longer, then let go.
        var waited = false;
        for (var i = 0; i < 600 && !run.IsCompleted; i++)
        {
            if ((int)(await Db.ScalarAsync(db.ConnectionString, """
                    SELECT COUNT(*) FROM sys.dm_tran_locks
                    WHERE resource_type = N'OBJECT' AND resource_associated_entity_id = @table
                      AND request_mode = N'Sch-M' AND request_status = N'WAIT'
                    """, ("@table", table)))! > 0)
            {
                waited = true;
                break;
            }

            await Task.Delay(100);
        }

        if (!waited)
        {
            await hold.CommitAsync();
            var early = await run;
            Assert.Fail($"the drop was never seen waiting for its lock (exit {early.Exit}): {early.Output} {early.Error}");
        }

        await Task.Delay(PeopleStepDSqlTimeout + 1000);
        await hold.CommitAsync();
        var (exit, output, error) = await run;

        Assert.True(exit == 0, output + error);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Empty(await PendingAsync(db));
    }

    private const int PeopleStepDSqlTimeout = DealerPlatform.Data.Sql.PeopleStepDSql.DropLockTimeoutMilliseconds;

    /// <summary>Task 8 review m5: change-log rows of a dealership missing from platform.Tenant cannot be rewritten; their number is printed.</summary>
    [Fact]
    public async Task Change_log_rows_of_no_listed_dealership_are_counted()
    {
        await using var db = await AtStepCAsync(async (scratch, people) =>
            await ConvertedAsync(scratch, people, await TenantAsync(scratch), "avery.sample@example.com", "Avery Sample"));
        await AuditAsync(db, Guid.NewGuid(), "User", Guid.NewGuid(), AuditSettings.Insert, null, new() { ["Email"] = Address, ["DisplayName"] = Name });

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.Contains("People audit rewrite: 1 change-log row(s) belong to no dealership in platform.Tenant and were not checked.", output,
            StringComparison.Ordinal);
        AssertNoPersonalData(output + error);
    }

    // ---------------------------------------------------------------- interruptions and second runs

    /// <summary>
    /// The rewrite and the rebuilds run outside a transaction: a run that stopped after any step of either migration leaves a database the
    /// next run completes, and a second complete run changes nothing.
    /// </summary>
    [Theory]
    [InlineData(1)] // the guards only
    [InlineData(2)] // and the rewrite
    [InlineData(3)] // and the count of rows of no listed dealership
    [InlineData(4)] // and the drop (and the invitation's backstop and drop)
    [InlineData(5)] // and the User rebuild
    [InlineData(6)] // and the AuditLog rebuild (not recorded), and the invitation's rebuild
    public async Task A_run_interrupted_after_any_step_is_finished_by_the_next_and_a_second_run_changes_nothing(int stepsDone)
    {
        Guid a = default, avery = default;
        await using var db = await AtStepCAsync(async (scratch, people) =>
        {
            a = await TenantAsync(scratch);
            avery = await ConvertedAsync(scratch, people, a, "avery.sample@example.com", "Avery Sample");
        });
        var old = await AuditAsync(db, a, "User", avery, AuditSettings.Insert, null, new() { ["Email"] = Address, ["DisplayName"] = Name });

        // The steps of both migrations, as EF runs them, the first stepsDone of each by hand (the platform one counts its 011 batches as step 1).
        var platformSteps = Steps(new PeoplePlaintextRemoved().UpOperations);
        var accountSteps = Steps(new DealerPlatform.Identity.Migrations.IdentityInvitePlaintextRemoved().UpOperations);
        Assert.Equal(6, platformSteps.Count);
        Assert.Equal(2, accountSteps.Count);
        foreach (var step in platformSteps.Take(stepsDone))
            foreach (var batch in step)
                await Db.ExecAsync(db.ConnectionString, batch);
        foreach (var step in accountSteps.Take(Math.Max(0, stepsDone == 6 ? 2 : stepsDone - 3)))
            foreach (var batch in step)
                await Db.ExecAsync(db.ConnectionString, batch);

        var (exit, output, error) = await MigratorWithStepDAsync(db);

        Assert.True(exit == 0, output + error);
        Assert.False(await PlainColumnExistsAsync(db));
        Assert.Null(await Db.ScalarAsync(db.ConnectionString, "SELECT COL_LENGTH(N'identity.Invite', N'Email')"));
        Assert.Empty(await PendingAsync(db));
        Assert.Equal("<set>", Value((await AuditRowsAsync(db, a))[old].After, "Email"));
        var audit = await AuditRowsAsync(db, a);
        var people = await Db.QueryAsync(db.ConnectionString, "SELECT CAST(COUNT(*) AS int) FROM sys.columns WHERE object_id = OBJECT_ID(N'platform.[User]')");

        var second = await MigratorWithStepDAsync(db);

        Assert.True(second.Exit == 0, second.Output + second.Error);
        Assert.DoesNotContain("People audit rewrite", second.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("People verification", second.Output, StringComparison.Ordinal); // no verification once step (d) is applied
        Assert.Equal(audit, await AuditRowsAsync(db, a));
        Assert.Equal(people.Single()[0], (await Db.QueryAsync(db.ConnectionString,
            "SELECT CAST(COUNT(*) AS int) FROM sys.columns WHERE object_id = OBJECT_ID(N'platform.[User]')")).Single()[0]);
        await using var core = People(db);
        await using var context = TenantScope.Create(sql, a, connectionString: db.ConnectionString);
        Assert.Equal("Avery Sample", (await core.Directory.PersonOfAsync(context, avery, default))?.DisplayName);
    }

    /// <summary>
    /// A migration's SQL operations grouped into the steps EF runs: consecutive operations in a transaction form one step, each operation run
    /// outside a transaction is a step of its own (the platform migration's first step is the 50163 check and 011's batches).
    /// </summary>
    private static List<List<string>> Steps(IReadOnlyList<MigrationOperation> operations)
    {
        var steps = new List<List<string>>();
        var inTransaction = false;
        foreach (var operation in operations.Cast<SqlOperation>())
        {
            if (operation.SuppressTransaction || !inTransaction)
                steps.Add([]);
            steps[^1].Add(operation.Sql);
            inTransaction = !operation.SuppressTransaction;
        }

        return steps;
    }

    /// <summary>
    /// Ruling Q5: the seam that holds step (d) back is internal and nothing outside the tests reaches it: no public member of the migrator takes
    /// it, the program calls the public entry point, and no source file outside tests passes it as true.
    /// </summary>
    [Fact]
    public void The_step_d_seam_cannot_be_reached_from_configuration_environment_or_command_line()
    {
        foreach (var type in new[] { typeof(MigratorCli), typeof(DatabaseMigrator) })
            foreach (var method in type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static))
                Assert.DoesNotContain(method.GetParameters(), p => p.Name == "holdStepD");
        Assert.Contains(typeof(MigratorCli).GetMethods(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static),
            m => m.GetParameters().Any(p => p.Name == "holdStepD")); // not vacuous: the seam exists, internal

        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "DealerPlatform.sln")))
            root = Path.GetDirectoryName(root)!;
        var program = File.ReadAllText(Path.Combine(root, "src/DealerPlatform.Migrator/Program.cs"));
        Assert.Contains("MigratorCli.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, Console.Error)", program, StringComparison.Ordinal);
        var outside = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => File.ReadAllText(f).Contains("holdStepD: true", StringComparison.Ordinal) || File.ReadAllText(f).Contains("holdStepD = true", StringComparison.Ordinal))
            .ToList();
        Assert.Empty(outside);
        var users = Directory.GetFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => File.ReadAllText(f).Contains("holdStepD", StringComparison.Ordinal))
            .Select(f => Path.GetFileName(f)).Distinct().Order(StringComparer.Ordinal).ToList();
        Assert.Equal(["DatabaseMigrator.cs", "MigratorCli.cs"], users);
    }
}
