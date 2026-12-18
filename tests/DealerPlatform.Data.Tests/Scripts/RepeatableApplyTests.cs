using DealerPlatform.Data.Sql;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Migrator;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// A fresh build (migrations, then repeatables, then policies and grants). Re-applying the repeatables (what every deploy does) must leave
/// routines, RLS predicates and role permissions exactly as they were. The deploy runs on a database of its own (people data encryption
/// Task 6): a migrator run converts the people it sees, and the shared database holds people other tests left plain, half converted or broken.
/// </summary>
[Collection("sql")]
public class RepeatableApplyTests(SqlServerFixture sql)
{
    private static Task<string> SnapshotAsync(string connectionString) => SchemaSnapshot.TakeAsync(connectionString,
        SchemaSnapshot.Routines, SchemaSnapshot.Triggers, SchemaSnapshot.Predicates, SchemaSnapshot.Permissions);

    [Fact]
    public async Task Reapplying_repeatables_leaves_routines_predicates_and_permissions_identical()
    {
        await using var database = await ScratchDatabase.CreateAsync(sql, "Reapply");
        await DatabaseMigrator.MigrateAsync(database.ConnectionString);
        var fresh = await SnapshotAsync(database.ConnectionString);
        Assert.Contains("security.usp_ApplyGrants", fresh);
        Assert.Contains("dp_app|1|G|EXECUTE", fresh);
        Assert.Contains("dp_platform|1|G|EXECUTE|web.usp_VerifySiteDomain", fresh);
        Assert.Contains("platform.trg_User_InsertGuard|False|False|INSERT|True|False", fresh);
        Assert.Contains("identity.usp_CreateInvite", fresh);
        Assert.Contains("dp_identity|1|G|EXECUTE|platform.usp_AcceptInviteLink", fresh);
        Assert.Contains("dp_identity|3|G|SELECT|identity", fresh);
        Assert.Contains("dp_scheduler|1|G|EXECUTE|platform.usp_ClaimDueJobs", fresh);

        // Exactly what a deploy does on an existing database (MigrateAsync re-applies every repeatable), done twice.
        await DatabaseMigrator.MigrateAsync(database.ConnectionString);
        await DatabaseMigrator.MigrateAsync(database.ConnectionString);

        Assert.Equal(fresh, await SnapshotAsync(database.ConnectionString));
    }

    [Fact]
    public async Task Every_routine_in_the_database_comes_from_a_repeatable_script()
    {
        // A routine only a migration creates (not in Sql/Repeatable) could never be fixed by a deploy.
        var routines = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT OBJECT_SCHEMA_NAME(o.object_id) + N'.' + o.name FROM sys.objects o
                WHERE o.type IN ('P', 'TR') AND o.is_ms_shipped = 0
                """))
            .Select(r => (string)r[0]!).ToList();
        var text = string.Join("\n", SqlScripts.RepeatableNames.Select(SqlScripts.Get));
        var missing = routines.Where(r =>
        {
            var (schema, name) = (r.Split('.')[0], r.Split('.')[1]);
            // Reserved-word schemas ([identity]) are always bracketed.
            return new[] { schema, $"[{schema}]" }.All(s =>
                !text.Contains($"{s}.{name} ", StringComparison.OrdinalIgnoreCase)
                && !text.Contains($"{s}.[{name}]", StringComparison.OrdinalIgnoreCase)
                && !text.Contains($"{s}.{name}\n", StringComparison.OrdinalIgnoreCase));
        }).ToList();
        Assert.True(missing.Count == 0, "Routines not defined by any repeatable script: " + string.Join(", ", missing));
    }

    /// <summary>
    /// Every module (procedure, trigger, function, view) in a migrated database was created with QUOTED_IDENTIFIER and ANSI_NULLS on. A module
    /// keeps the settings it was created with, and a write from it to a table with a filtered index (platform.User among about fifty) fails
    /// with error 1934 when either was off; sqlcmd without -I creates modules with QUOTED_IDENTIFIER off.
    /// </summary>
    [Fact]
    public async Task Every_module_was_created_with_quoted_identifier_and_ansi_nulls_on()
    {
        var offenders = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT OBJECT_SCHEMA_NAME(object_id) + N'.' + OBJECT_NAME(object_id) FROM sys.sql_modules
                WHERE uses_quoted_identifier = 0 OR uses_ansi_nulls = 0
                """))
            .Select(r => (string)r[0]!).ToList();
        Assert.True(offenders.Count == 0, "Modules created with QUOTED_IDENTIFIER or ANSI_NULLS off: " + string.Join(", ", offenders));
        Assert.Equal(0, (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.sql_modules WHERE uses_quoted_identifier = 0 OR uses_ansi_nulls = 0"))!);
    }
}
