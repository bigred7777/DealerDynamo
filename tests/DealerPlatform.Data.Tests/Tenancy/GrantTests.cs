using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

[Collection("sql")]
public class GrantTests(SqlServerFixture sql)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static async Task AssertDeniedAsync(Func<Task> act)
    {
        var e = await Assert.ThrowsAsync<SqlException>(act);
        Assert.True(Db.IsPermissionDenied(e), $"Expected permission denied, got {e.Number}: {e.Message}");
    }

    private static readonly Dictionary<string, string[]> Implied = new()
    {
        ["ReadWriteDelete"] = ["DELETE", "INSERT", "SELECT", "UPDATE"],
        ["ReadWrite"] = ["INSERT", "SELECT", "UPDATE"],
        ["ReadInsert"] = ["INSERT", "SELECT"],
        ["ReadOnly"] = ["SELECT"],
        ["ReadProcWrite"] = ["SELECT"],
        ["ProcOnly"] = [],
        ["None"] = [],
    };

    [Fact]
    public async Task Every_table_has_table_access_row()
    {
        var missing = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT s.name + '.' + t.name
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE t.is_ms_shipped = 0
              AND NOT EXISTS (SELECT 1 FROM security.TableAccess a WHERE a.SchemaName = s.name AND a.TableName = t.name);
            """);
        Assert.True(missing.Count == 0, "Tables without a TableAccess row: " + string.Join(", ", missing.Select(r => r[0])));

        var stale = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT a.SchemaName + '.' + a.TableName FROM security.TableAccess a
            WHERE OBJECT_ID(QUOTENAME(a.SchemaName) + '.' + QUOTENAME(a.TableName), 'U') IS NULL;
            """);
        Assert.True(stale.Count == 0, "TableAccess rows for missing tables: " + string.Join(", ", stale.Select(r => r[0])));
    }

    [Fact]
    public async Task App_effective_permissions_match_manifest()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var manifest = await Db.QueryAsync(conn, "SELECT SchemaName, TableName, AppAccess FROM security.TableAccess ORDER BY 1, 2");
        var denies = (await Db.QueryAsync(conn, "SELECT SchemaName, TableName, ColumnName, Permission FROM security.ColumnDeny"))
            .Select(r => ((string)r[0]!, (string)r[1]!, (string)r[2]!, (string)r[3]!)).ToHashSet();
        Assert.NotEmpty(manifest);

        // fn_my_permissions/HAS_PERMS_BY_NAME mirror the current table's INSERT onto its system-versioned history table,
        // although the engine rejects every write to it (SalesSchemaTests proves that). Only that mirrored INSERT is ignored
        // here; everything else is compared, and the real grants are asserted from sys.database_permissions below.
        var history = (await Db.QueryAsync(conn, "SELECT SCHEMA_NAME(schema_id) + '.' + name FROM sys.tables WHERE temporal_type = 1"))
            .Select(r => (string)r[0]!).ToHashSet();
        Assert.NotEmpty(history);
        foreach (var h in history)
        {
            var granted = (await Db.QueryAsync(conn, """
                SELECT permission_name FROM sys.database_permissions
                WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app') AND class = 1 AND state IN ('G','W')
                  AND major_id = OBJECT_ID(@n)
                """, ("@n", h))).Select(r => (string)r[0]!).Order().ToArray();
            Assert.Equal(["SELECT"], granted);
        }

        var problems = new List<string>();
        foreach (var row in manifest)
        {
            var (schema, table, access) = ((string)row[0]!, (string)row[1]!, (string)row[2]!);
            var name = $"[{schema}].[{table}]";
            var columns = (await Db.QueryAsync(conn,
                    "SELECT name FROM sys.columns WHERE object_id = OBJECT_ID(@n)", ("@n", name)))
                .Select(r => (string)r[0]!).ToList();
            var perms = await Db.QueryAsync(conn, """
                EXECUTE AS USER = N'dp_app_test';
                SELECT subentity_name, permission_name FROM fn_my_permissions(@n, 'OBJECT');
                REVERT;
                """, ("@n", name));

            var isHistory = history.Contains($"{schema}.{table}");
            var objectLevel = perms.Where(p => (string)p[0]! == "").Select(p => (string)p[1]!)
                .Where(p => !(isHistory && p == "INSERT")).Order().ToArray();
            var expected = Implied[access];
            // A column-level DENY removes the table-wide permission (the remaining columns stay granted, checked per column below).
            var expectedObject = expected.Where(p => !denies.Any(d => d.Item1 == schema && d.Item2 == table && d.Item4 == p)).ToArray();
            if (!objectLevel.SequenceEqual(expectedObject))
                problems.Add($"{schema}.{table} ({access}): object permissions [{string.Join(",", objectLevel)}], expected [{string.Join(",", expectedObject)}]");

            foreach (var column in columns)
            {
                var actualCol = perms.Where(p => (string)p[0]! == column).Select(p => (string)p[1]!)
                    .Where(p => !(isHistory && p == "INSERT")).Order().ToArray();
                var expectedCol = expected.Where(p => p is "SELECT" or "UPDATE")
                    .Where(p => !denies.Contains((schema, table, column, p))).Order().ToArray();
                if (!actualCol.SequenceEqual(expectedCol))
                    problems.Add($"{schema}.{table}.{column} ({access}): column permissions [{string.Join(",", actualCol)}], expected [{string.Join(",", expectedCol)}]");
            }
        }

        Assert.True(problems.Count == 0, "Effective permission mismatches for dp_app_test:\n" + string.Join("\n", problems));
    }

    [Fact]
    public async Task App_can_execute_exactly_the_proc_access_procedures()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var allowed = (await Db.QueryAsync(conn, "SELECT SchemaName + '.' + ProcName FROM security.ProcAccess"))
            .Select(r => (string)r[0]!).ToHashSet();
        Assert.Contains("platform.usp_ResolveIdentity", allowed);
        Assert.Contains("platform.usp_ProvisionTenantRoles", allowed);

        var procs = await Db.QueryAsync(conn, """
            EXECUTE AS USER = N'dp_app_test';
            SELECT s.name + '.' + p.name,
                   HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(p.name), 'OBJECT', 'EXECUTE')
            FROM sys.procedures p JOIN sys.schemas s ON s.schema_id = p.schema_id;
            REVERT;
            """);
        // Under EXECUTE AS the user only sees metadata it has permissions on, so list procedures as admin too.
        var all = (await Db.QueryAsync(conn, "SELECT s.name + '.' + p.name FROM sys.procedures p JOIN sys.schemas s ON s.schema_id = p.schema_id"))
            .Select(r => (string)r[0]!).ToList();
        var executable = procs.Where(r => Convert.ToInt32(r[1]) == 1).Select(r => (string)r[0]!).ToHashSet();
        foreach (var p in all)
            Assert.True(executable.Contains(p) == allowed.Contains(p), $"{p}: executable={executable.Contains(p)}, in ProcAccess={allowed.Contains(p)}");
    }

    [Fact]
    public async Task App_role_holds_no_permissions_outside_manifest()
    {
        // Everything dp_app holds must be a table grant, a ProcOnly / ReadProcWrite deny, a column deny, or EXECUTE from ProcAccess / its types.
        var unexpected = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT p.class_desc, p.state_desc, p.permission_name, OBJECT_SCHEMA_NAME(p.major_id), OBJECT_NAME(p.major_id), p.minor_id
            FROM sys.database_permissions p
            WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app')
              AND NOT (p.class = 1 AND p.minor_id = 0 AND p.state = 'G' AND p.permission_name IN ('SELECT','INSERT','UPDATE','DELETE')
                       AND EXISTS (SELECT 1 FROM security.TableAccess a
                                   WHERE OBJECT_ID(QUOTENAME(a.SchemaName) + '.' + QUOTENAME(a.TableName), 'U') = p.major_id))
              AND NOT (p.class = 1 AND p.minor_id = 0 AND p.state = 'D' AND p.permission_name IN ('SELECT','INSERT','UPDATE','DELETE')
                       AND EXISTS (SELECT 1 FROM security.TableAccess a WHERE a.AppAccess = 'ProcOnly'
                                   AND OBJECT_ID(QUOTENAME(a.SchemaName) + '.' + QUOTENAME(a.TableName)) = p.major_id))
              AND NOT (p.class = 1 AND p.minor_id = 0 AND p.state = 'D' AND p.permission_name IN ('INSERT','UPDATE','DELETE')
                       AND EXISTS (SELECT 1 FROM security.TableAccess a WHERE a.AppAccess = 'ReadProcWrite'
                                   AND OBJECT_ID(QUOTENAME(a.SchemaName) + '.' + QUOTENAME(a.TableName)) = p.major_id))
              AND NOT (p.class = 1 AND p.minor_id > 0 AND p.state = 'D'
                       AND EXISTS (SELECT 1 FROM security.ColumnDeny d
                                   WHERE OBJECT_ID(QUOTENAME(d.SchemaName) + '.' + QUOTENAME(d.TableName)) = p.major_id
                                     AND COL_NAME(p.major_id, p.minor_id) = d.ColumnName COLLATE DATABASE_DEFAULT
                                     AND d.Permission = p.permission_name COLLATE DATABASE_DEFAULT))
              AND NOT (p.class = 1 AND p.minor_id = 0 AND p.state = 'G' AND p.permission_name = 'EXECUTE'
                       AND EXISTS (SELECT 1 FROM security.ProcAccess a
                                   WHERE OBJECT_ID(QUOTENAME(a.SchemaName) + '.' + QUOTENAME(a.ProcName)) = p.major_id))
              AND NOT (p.class = 6 AND p.state = 'G' AND p.permission_name = 'EXECUTE');
            """);
        Assert.True(unexpected.Count == 0, "Unexpected dp_app permissions:\n" +
            string.Join("\n", unexpected.Select(r => string.Join(" ", r))));

        // The test logins carry no permissions of their own beyond CONNECT; everything comes from their role.
        var direct = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT USER_NAME(grantee_principal_id), permission_name FROM sys.database_permissions
            WHERE grantee_principal_id IN (DATABASE_PRINCIPAL_ID(N'dp_app_test'), DATABASE_PRINCIPAL_ID(N'dp_relay_test'), DATABASE_PRINCIPAL_ID(N'dp_platform_test'),
                                           DATABASE_PRINCIPAL_ID(N'dp_identity_test'), DATABASE_PRINCIPAL_ID(N'dp_scheduler_test'))
              AND permission_name <> 'CONNECT';
            """);
        Assert.Empty(direct);

        // public holds nothing on user objects, and each test login is in exactly its one role.
        var publicGrants = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT OBJECT_SCHEMA_NAME(major_id) + '.' + OBJECT_NAME(major_id), permission_name FROM sys.database_permissions
            WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'public') AND class = 1
              AND OBJECT_SCHEMA_NAME(major_id) NOT IN (N'sys', N'INFORMATION_SCHEMA');
            """);
        Assert.Empty(publicGrants);

        var memberships = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT m.name + '>' + r.name FROM sys.database_role_members rm
                JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
                JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
                WHERE m.name IN (N'dp_app_test', N'dp_relay_test', N'dp_platform_test', N'dp_identity_test', N'dp_scheduler_test',
                                 N'dp_app', N'dp_relay', N'dp_platform', N'dp_identity', N'dp_scheduler');
                """))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["dp_app_test>dp_app", "dp_identity_test>dp_identity", "dp_platform>dp_app", "dp_platform_test>dp_platform", "dp_relay_test>dp_relay",
                      "dp_scheduler_test>dp_scheduler"], memberships);
    }

    [Fact]
    public async Task Identity_role_holds_exactly_the_identity_schema_and_the_link_procedure()
    {
        var permissions = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT p.state_desc COLLATE DATABASE_DEFAULT + ' ' + p.permission_name COLLATE DATABASE_DEFAULT + ' '
                       + CASE p.class WHEN 3 THEN 'SCHEMA::' + SCHEMA_NAME(p.major_id)
                                      WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) + '.' + OBJECT_NAME(p.major_id)
                                      ELSE p.class_desc COLLATE DATABASE_DEFAULT END
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_identity');
                """))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        // dp_identity writes invites only through the procedures (ownership chaining); it may read them.
        Assert.Equal(new[]
        {
            "DENY DELETE identity.__AccountsMigrationsHistory",
            "DENY INSERT identity.__AccountsMigrationsHistory",
            "DENY UPDATE identity.__AccountsMigrationsHistory",
            "DENY DELETE identity.Invite",
            "DENY INSERT identity.Invite",
            "DENY UPDATE identity.Invite",
            "GRANT DELETE SCHEMA::identity",
            "GRANT EXECUTE platform.usp_AcceptInviteLink",
            "GRANT EXECUTE platform.usp_AcceptInviteLinkV2",
            "GRANT INSERT SCHEMA::identity",
            "GRANT SELECT SCHEMA::identity",
            "GRANT UPDATE SCHEMA::identity",
        }.Order(StringComparer.Ordinal), permissions);

        // dp_app (and so dp_platform, its member) holds nothing in schema identity but the DENY on the ProcOnly invite table and EXECUTE on
        // usp_CreateInvite, (account recovery Task 1) usp_ResetTwoFactor and (people data encryption Task 1) usp_CreateInviteV2.
        var app = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT USER_NAME(p.grantee_principal_id) + ' ' + p.state_desc COLLATE DATABASE_DEFAULT + ' ' + p.permission_name COLLATE DATABASE_DEFAULT + ' ' + OBJECT_NAME(p.major_id)
                FROM sys.database_permissions p
                WHERE p.grantee_principal_id IN (DATABASE_PRINCIPAL_ID(N'dp_app'), DATABASE_PRINCIPAL_ID(N'dp_platform'))
                  AND ((p.class = 1 AND OBJECT_SCHEMA_NAME(p.major_id) = N'identity') OR (p.class = 3 AND SCHEMA_NAME(p.major_id) = N'identity'));
                """))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(
        [
            "dp_app DENY DELETE Invite", "dp_app DENY INSERT Invite", "dp_app DENY SELECT Invite", "dp_app DENY UPDATE Invite",
            "dp_app GRANT EXECUTE usp_CreateInvite", "dp_app GRANT EXECUTE usp_CreateInviteV2", "dp_app GRANT EXECUTE usp_ResetTwoFactor",
            "dp_platform GRANT EXECUTE usp_CreateInvite", "dp_platform GRANT EXECUTE usp_CreateInviteV2",
        ], app);
    }

    /// <summary>
    /// People data encryption Task 1: the three successor procedures are executable by exactly the logins of the procedures they replace.
    /// usp_CreateInviteV2 is in security.ProcAccess (dp_app and its members, dp_platform also by its inline grant); usp_AcceptInviteLinkV2 only
    /// by dp_identity; usp_CreateTenantV2 only by dp_platform (never in the manifest, so dp_app cannot run it).
    /// </summary>
    [Fact]
    public async Task Successor_procedures_are_executable_by_exactly_the_logins_of_their_predecessors()
    {
        Assert.Equal(1, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_CreateInviteV2'"))!);
        Assert.Equal(0, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM security.ProcAccess WHERE ProcName IN (N'usp_AcceptInviteLinkV2', N'usp_CreateTenantV2')"))!);

        var expected = new Dictionary<string, string[]>
        {
            // dp_killswitch is a member of dp_app, so it holds every security.ProcAccess procedure (usp_CreateInvite too).
            ["[identity].usp_CreateInviteV2"] = ["dp_app_test", "dp_platform_test", "dp_killswitch_test"],
            ["platform.usp_AcceptInviteLinkV2"] = ["dp_identity_test"],
            ["platform.usp_CreateTenantV2"] = ["dp_platform_test"],
        };
        string[] logins = ["dp_app_test", "dp_platform_test", "dp_identity_test", "dp_relay_test", "dp_scheduler_test", "dp_killswitch_test"];
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var problems = new List<string>();
        foreach (var (procedure, allowed) in expected)
        {
            Assert.NotNull(await Db.ScalarAsync(conn, "SELECT OBJECT_ID(@p, N'P')", ("@p", procedure)));
            foreach (var login in logins)
            {
                var can = Convert.ToInt32(await Db.ScalarAsync(conn, $"""
                    EXECUTE AS USER = N'{login}';
                    SELECT HAS_PERMS_BY_NAME(N'{procedure}', 'OBJECT', 'EXECUTE');
                    REVERT;
                    """), System.Globalization.CultureInfo.InvariantCulture);
                if ((can == 1) != allowed.Contains(login))
                    problems.Add($"{login}: EXECUTE on {procedure} is {can}");
            }
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public async Task Only_the_app_and_operator_logins_may_reset_two_factor_and_the_app_login_still_cannot_touch_the_account_tables()
    {
        // Account recovery Task 1: identity.usp_ResetTwoFactor is in security.ProcAccess (dp_app; dp_platform through its membership) and no
        // other login may run it. Running it does not widen what the app login can do to the account store's tables directly.
        Assert.Equal(1, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_ResetTwoFactor'"))!);
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        foreach (var (user, expected) in new[]
                 {
                     ("dp_app_test", 1), ("dp_platform_test", 1), ("dp_identity_test", 0), ("dp_relay_test", 0), ("dp_scheduler_test", 0),
                 })
        {
            var can = Convert.ToInt32(await Db.ScalarAsync(conn, $"""
                EXECUTE AS USER = N'{user}';
                SELECT HAS_PERMS_BY_NAME(N'[identity].usp_ResetTwoFactor', 'OBJECT', 'EXECUTE');
                REVERT;
                """), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(expected == can, $"{user}: EXECUTE on identity.usp_ResetTwoFactor is {can}, expected {expected}");
        }

        foreach (var statement in new[]
                 {
                     "SELECT TOP (1) Id FROM [identity].Account",
                     "SELECT TOP (1) UserId FROM [identity].AccountToken",
                     "UPDATE [identity].Account SET TwoFactorEnabled = 0 WHERE 1 = 0",
                     "DELETE [identity].AccountToken WHERE 1 = 0",
                 })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, $"EXECUTE AS USER = N'dp_app_test'; BEGIN TRY {statement}; END TRY BEGIN CATCH REVERT; THROW; END CATCH; REVERT;"));
            Assert.True(Db.IsPermissionDenied(e), $"{statement}: {e.Number}");
        }
    }

    /// <summary>
    /// The start-up check reads the applied migrations of both chains through <c>platform.usp_ListAppliedMigrations</c>: dp_app and its members
    /// may run it, no other login may, and none of them can read either history table through it (the account store's own login reads its own).
    /// </summary>
    [Fact]
    public async Task The_app_login_lists_the_applied_migrations_without_any_right_on_the_history_tables()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        foreach (var (user, expected) in new[]
                 {
                     ("dp_app_test", 1), ("dp_platform_test", 1), ("dp_killswitch_test", 1), ("dp_identity_test", 0), ("dp_relay_test", 0),
                     ("dp_scheduler_test", 0),
                 })
        {
            var can = Convert.ToInt32(await Db.ScalarAsync(conn, $"""
                EXECUTE AS USER = N'{user}';
                SELECT ISNULL(HAS_PERMS_BY_NAME(N'platform.usp_ListAppliedMigrations', 'OBJECT', 'EXECUTE'), 0);
                REVERT;
                """), System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(expected == can, $"{user}: EXECUTE on platform.usp_ListAppliedMigrations is {can}, expected {expected}");
        }

        var listed = (await Db.QueryAsync(sql.AppConnectionString, "EXEC platform.usp_ListAppliedMigrations"))
            .Select(r => $"{r[0]} {r[1]}").Order(StringComparer.Ordinal).ToArray();
        var applied = (await Db.QueryAsync(conn, "SELECT N'Platform ' + MigrationId FROM dbo.__EFMigrationsHistory"))
            .Concat(await Db.QueryAsync(conn, "SELECT N'Accounts ' + MigrationId FROM [identity].__AccountsMigrationsHistory"))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Contains("Accounts 20261205162145_AccountStore", applied);
        Assert.Equal(applied, listed);

        foreach (var table in new[] { "dbo.__EFMigrationsHistory", "[identity].__AccountsMigrationsHistory" })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.QueryAsync(sql.AppConnectionString, $"SELECT MigrationId FROM {table}"));
            Assert.True(Db.IsPermissionDenied(e), $"{table}: {e.Number}");
        }
    }

    [Fact]
    public async Task App_login_may_delete_a_tenant_setting_of_its_own_tenant_only()
    {
        // Plan 7 Task 1 (migration PlatformTenantSettingDealerClear): a dealer clears a store's own value on the app login, so the manifest row
        // is ReadWriteDelete; the operator login keeps its inline grant from staff console Task 12 (PlatformTenantSettingClear).
        var grants = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT USER_NAME(grantee_principal_id) + ' ' + state_desc COLLATE DATABASE_DEFAULT FROM sys.database_permissions
                WHERE class = 1 AND major_id = OBJECT_ID(N'platform.TenantSetting') AND permission_name = 'DELETE'
                ORDER BY 1;
                """))
            .Select(r => (string)r[0]!).ToArray();
        Assert.Equal(["dp_app GRANT", "dp_platform GRANT"], grants);
        Assert.Equal("ReadWriteDelete", await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'TenantSetting'"));

        // Row-level security binds the app login's DELETE: pinned to tenant A, it cannot delete tenant B's row, even by id.
        var (a, _) = await TestData.SeedTenantAsync(sql, "AppSetA " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "AppSetB " + Unique());
        Guid aRow, bRow;
        await using (var db = TenantScope.Create(sql, a))
        {
            var row = new TenantSetting { TenantId = a, Key = "sms.senderName", Value = "A Motors" };
            db.Add(row);
            await db.SaveChangesAsync();
            aRow = row.Id;
        }
        await using (var db = TenantScope.Create(sql, b))
        {
            var row = new TenantSetting { TenantId = b, Key = "sms.senderName", Value = "B Motors" };
            db.Add(row);
            await db.SaveChangesAsync();
            bRow = row.Id;
        }

        await using (var app = await Db.OpenAsync(sql.AppConnectionString, a))
        {
            Assert.Equal(0, (int)(await Db.ScalarAsync(app, "DELETE platform.TenantSetting WHERE Id = @id; SELECT @@ROWCOUNT;", ("@id", bRow)))!);
            Assert.Equal(0, (int)(await Db.ScalarAsync(app, "DELETE platform.TenantSetting WHERE TenantId = @t; SELECT @@ROWCOUNT;", ("@t", b)))!);
            Assert.Equal(1, (int)(await Db.ScalarAsync(app, "DELETE platform.TenantSetting WHERE Id = @id; SELECT @@ROWCOUNT;", ("@id", aRow)))!);
        }
        // Without a tenant in SESSION_CONTEXT the app login deletes nothing at all.
        await using (var none = await Db.OpenAsync(sql.AppConnectionString))
            Assert.Equal(0, (int)(await Db.ScalarAsync(none, "DELETE platform.TenantSetting WHERE Id = @id; SELECT @@ROWCOUNT;", ("@id", bRow)))!);
        await using (var admin = await Db.OpenAsync(sql.AdminConnectionString, b))
            Assert.Equal(1, (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE Id = @id", ("@id", bRow)))!);
    }

    [Fact]
    public async Task Operator_login_deletes_only_the_pinned_tenants_settings()
    {
        // Row-level security still binds the DELETE grant: pinned to tenant A, the operator login cannot delete tenant B's row.
        var (a, _) = await TestData.SeedTenantAsync(sql, "SetA " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "SetB " + Unique());
        Guid aRow, bRow;
        await using (var db = TenantScope.Create(sql, a))
        {
            var row = new TenantSetting { TenantId = a, Key = "sms.senderName", Value = "A Motors" };
            db.Add(row);
            await db.SaveChangesAsync();
            aRow = row.Id;
        }
        await using (var db = TenantScope.Create(sql, b))
        {
            var row = new TenantSetting { TenantId = b, Key = "sms.senderName", Value = "B Motors" };
            db.Add(row);
            await db.SaveChangesAsync();
            bRow = row.Id;
        }

        await using (var platform = await Db.OpenAsync(sql.PlatformConnectionString, a))
        {
            Assert.Equal(0, (int)(await Db.ScalarAsync(platform, "DELETE platform.TenantSetting WHERE Id = @id; SELECT @@ROWCOUNT;", ("@id", bRow)))!);
            Assert.Equal(1, (int)(await Db.ScalarAsync(platform, "DELETE platform.TenantSetting WHERE Id = @id; SELECT @@ROWCOUNT;", ("@id", aRow)))!);
        }
        await using (var admin = await Db.OpenAsync(sql.AdminConnectionString, b))
            Assert.Equal(1, (int)(await Db.ScalarAsync(admin, "SELECT COUNT(*) FROM platform.TenantSetting WHERE Id = @id", ("@id", bRow)))!);
    }

    [Fact]
    public async Task Read_proc_write_tables_grant_select_and_explicitly_deny_writes()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var tables = (await Db.QueryAsync(conn, "SELECT SchemaName + '.' + TableName FROM security.TableAccess WHERE AppAccess = N'ReadProcWrite' ORDER BY 1"))
            .Select(r => (string)r[0]!).ToArray();
        // The ledger is readable but written only by accounting.usp_PostJournalEntry; routing tables stay ProcOnly.
        Assert.Equal(["accounting.AccountBalance", "accounting.JournalEntry", "accounting.JournalLine"], tables);
        Assert.Equal("ProcOnly", await Db.ScalarAsync(conn, "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'IdentityRoute'"));

        foreach (var table in tables)
        {
            var perms = (await Db.QueryAsync(conn, """
                    SELECT state + ':' + permission_name FROM sys.database_permissions
                    WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app') AND class = 1 AND minor_id = 0 AND major_id = OBJECT_ID(@n)
                    """, ("@n", table)))
                .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(["D:DELETE", "D:INSERT", "D:UPDATE", "G:SELECT"], perms);
        }
    }

    [Fact]
    public async Task App_cannot_update_global_or_tenant_rows()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "G " + Unique());
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE platform.Permission SET Description = Description"));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE platform.Tenant SET Name = Name WHERE Id = @t", ("@t", t)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM platform.Tenant WHERE Id = @t", ("@t", t)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM platform.RoleTemplate"));
    }

    [Fact]
    public async Task App_cannot_update_or_delete_audit_log()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Audit " + Unique());
        var log = new AuditLog { TenantId = t, EntityType = "Rooftop", EntityId = Guid.NewGuid(), Action = "Create", At = DateTime.UtcNow };
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(log);
            await db.SaveChangesAsync(); // append is allowed
        }

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE platform.AuditLog SET Action = N'Tamper' WHERE Id = @id", ("@id", log.Id)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM platform.AuditLog WHERE Id = @id", ("@id", log.Id)));
        Assert.Equal(1, (int)(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.AuditLog WHERE Id = @id", ("@id", log.Id)))!);
    }

    /// <summary>Chat plan Task 1: chat.Message is ReadInsert, so a stored message can be neither edited nor deleted by the app login.</summary>
    [Fact]
    public async Task App_login_cannot_update_or_delete_a_chat_message()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "ChatGrant " + Unique());
        var user = await TestPeople.NewAsync(sql, t, Unique() + "@example.com", "U", UserStatus.Active);
        var thread = new ChatThread { TenantId = t, Kind = ChatThreadKind.Support };
        await using (var db = TenantScope.Create(sql, t))
        {
            db.AddRange(user, thread);
            await db.SaveChangesAsync();
        }

        var message = new ChatMessage
        {
            TenantId = t, ThreadId = thread.Id, Seq = 1, SenderKind = ChatSenderKind.User, SenderUserId = user.Id, Body = "Hello",
            SentAt = DateTime.UtcNow, ClientMessageId = Guid.NewGuid(),
        };
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(message);
            await db.SaveChangesAsync(); // sending is allowed
        }

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE chat.Message SET Body = N'Edited' WHERE Id = @id", ("@id", message.Id)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM chat.Message WHERE Id = @id", ("@id", message.Id)));
        Assert.Equal("Hello", await Db.ScalarAsync(conn, "SELECT Body FROM chat.Message WHERE Id = @id", ("@id", message.Id)));

        // Threads and memberships are written (counters, read positions) but never deleted.
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM chat.Thread WHERE Id = @id", ("@id", thread.Id)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM chat.ThreadMember"));
        Assert.Equal(["Message|ReadInsert", "Thread|ReadWrite", "ThreadMember|ReadWrite"], (await Db.QueryAsync(sql.AdminConnectionString,
                "SELECT TableName + N'|' + AppAccess FROM security.TableAccess WHERE SchemaName = N'chat' AND TableName <> N'SupportInbox' ORDER BY TableName"))
            .Select(r => (string)r[0]!));
    }

    /// <summary>
    /// Chat plan Task 1: chat.SupportInbox is outside RLS, so the app login (and the staff login, its member) may not touch it directly:
    /// ProcOnly denies SELECT and every write. The app reaches it only through chat.usp_TouchSupportInbox (ownership chaining).
    /// </summary>
    [Fact]
    public async Task App_login_cannot_read_the_support_inbox_table()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "ChatInbox " + Unique());
        Assert.Equal("ProcOnly", await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'chat' AND TableName = N'SupportInbox'"));

        foreach (var cs in new[] { sql.AppConnectionString, sql.PlatformConnectionString })
        {
            await using var conn = await Db.OpenAsync(cs, t);
            await AssertDeniedAsync(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM chat.SupportInbox"));
            await AssertDeniedAsync(() => Db.ExecAsync(conn,
                "INSERT chat.SupportInbox (TenantId, LastMessageAt) VALUES (@t, SYSUTCDATETIME())", ("@t", t)));
            await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE chat.SupportInbox SET WaitingSince = NULL WHERE TenantId = @t", ("@t", t)));
            await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM chat.SupportInbox WHERE TenantId = @t", ("@t", t)));
        }

        // The procedure path works for the same login.
        await using (var app = await Db.OpenAsync(sql.AppConnectionString, t))
            await Db.ExecAsync(app, "EXEC chat.usp_TouchSupportInbox @LastMessageAt = @at, @FromDealer = 1", ("@at", DateTime.UtcNow));
        Assert.Equal(1, await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COUNT(*) FROM chat.SupportInbox WHERE TenantId = @t", ("@t", t)));
    }

    private sealed class RouteRow { public Guid TenantId { get; set; } public Guid UserId { get; set; } }

    [Fact]
    public async Task Identity_route_is_maintained_by_trigger_and_read_only_through_procedure()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Route " + Unique());
        var subject = "route-" + Unique();
        var user = await TestPeople.NewAsync(sql, t, Unique() + "@x.test", "U", UserStatus.Active);
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        // The trigger writes IdentityRoute although dp_platform (a dp_app member) is denied on it: ownership chaining.
        await Routing.LinkIdentityAsync(sql, t, user.Id, subject);

        await using (var anon = TenantScope.Create(sql, null))
        {
            var row = Assert.Single(await anon.Database
                .SqlQuery<RouteRow>($"EXEC platform.usp_ResolveIdentity @Subject={subject}").ToListAsync());
            Assert.Equal((t, user.Id), (row.TenantId, row.UserId));
        }

        Assert.Equal(1, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM platform.IdentityRoute WHERE IdentityProviderSubject = @s", ("@s", subject)))!);

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        await AssertDeniedAsync(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.IdentityRoute"));
        await AssertDeniedAsync(() => Db.ExecAsync(conn,
            "INSERT platform.IdentityRoute (IdentityProviderSubject, TenantId, UserId) VALUES (N'forged', @t, @t)", ("@t", t)));
        await AssertDeniedAsync(() => Db.ExecAsync(conn, "DELETE FROM platform.IdentityRoute"));
    }

    [Fact]
    public async Task Column_deny_rows_are_applied_and_removable()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Col " + Unique());
        try
        {
            await Db.ExecAsync(sql.AdminConnectionString, """
                INSERT security.ColumnDeny (SchemaName, TableName, ColumnName, Permission) VALUES (N'platform', N'Rooftop', N'Name', N'UPDATE');
                EXEC security.usp_ApplyGrants;
                """);

            await using (var conn = await Db.OpenAsync(sql.AppConnectionString, t))
            {
                await AssertDeniedAsync(() => Db.ExecAsync(conn, "UPDATE platform.Rooftop SET Name = N'Renamed' WHERE Id = @r", ("@r", rooftop)));
                Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE platform.Rooftop SET DealerCode = @c WHERE Id = @r",
                    ("@c", "C-" + Unique()), ("@r", rooftop)));
            }
        }
        finally
        {
            await Db.ExecAsync(sql.AdminConnectionString, """
                DELETE security.ColumnDeny WHERE SchemaName = N'platform' AND TableName = N'Rooftop' AND ColumnName = N'Name';
                EXEC security.usp_ApplyGrants;
                """);
        }

        await using var after = await Db.OpenAsync(sql.AppConnectionString, t);
        Assert.Equal(1, await Db.ExecAsync(after, "UPDATE platform.Rooftop SET Name = N'Renamed' WHERE Id = @r", ("@r", rooftop)));
    }

    private const string PermissionSnapshotSql = """
        SELECT class, major_id, minor_id, permission_name, state
        FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app')
        ORDER BY class, major_id, minor_id, permission_name, state;
        """;

    private async Task<string> PermissionSnapshotAsync() =>
        string.Join("\n", (await Db.QueryAsync(sql.AdminConnectionString, PermissionSnapshotSql)).Select(r => string.Join("|", r)));

    [Fact]
    public async Task Apply_grants_is_repeatable()
    {
        var before = await PermissionSnapshotAsync();
        Assert.NotEmpty(before);
        await Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;");
        Assert.Equal(before, await PermissionSnapshotAsync());
    }

    [Fact]
    public async Task Apply_grants_throws_for_table_without_access_row_and_changes_nothing()
    {
        var before = await PermissionSnapshotAsync();
        try
        {
            await Db.ExecAsync(sql.AdminConnectionString, "CREATE TABLE platform.NoAccessRowTest (Id int NOT NULL PRIMARY KEY);");
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;"));
            Assert.Contains("NoAccessRowTest", e.Message);
            Assert.Equal(before, await PermissionSnapshotAsync());
        }
        finally
        {
            await Db.ExecAsync(sql.AdminConnectionString, "DROP TABLE IF EXISTS platform.NoAccessRowTest;");
        }
    }
}
