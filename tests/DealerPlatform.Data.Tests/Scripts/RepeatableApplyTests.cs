using DealerPlatform.Data.Sql;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Migrator;

namespace DealerPlatform.Data.Tests.Scripts;

/// <summary>
/// The fixture's database is a fresh build (migrations, then repeatables, then policies and grants). Re-applying the repeatables
/// (what every deploy does) must leave routines, RLS predicates and role permissions exactly as they were.
/// </summary>
[Collection("sql")]
public class RepeatableApplyTests(SqlServerFixture sql)
{
    private async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var query in new[]
                 {
                     """
                     SELECT OBJECT_SCHEMA_NAME(m.object_id) + N'.' + OBJECT_NAME(m.object_id), o.type, m.definition
                     FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
                     WHERE o.is_ms_shipped = 0
                     ORDER BY 1
                     """,
                     """
                     SELECT OBJECT_SCHEMA_NAME(t.parent_id) + N'.' + t.name, t.is_disabled, t.is_instead_of_trigger,
                            e.type_desc, e.is_first, e.is_last
                     FROM sys.triggers t JOIN sys.trigger_events e ON e.object_id = t.object_id
                     WHERE t.parent_class = 1 ORDER BY 1, 4
                     """,
                     """
                     SELECT pol.name, pol.is_enabled, pol.is_schema_bound,
                            OBJECT_SCHEMA_NAME(p.target_object_id) + N'.' + OBJECT_NAME(p.target_object_id),
                            p.predicate_type, p.operation, p.predicate_definition
                     FROM sys.security_predicates p JOIN sys.security_policies pol ON pol.object_id = p.object_id
                     ORDER BY 1, 4, 5, 6
                     """,
                     """
                     SELECT USER_NAME(p.grantee_principal_id), p.class, p.state, p.permission_name,
                            CASE p.class WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) + N'.' + OBJECT_NAME(p.major_id)
                                         WHEN 3 THEN SCHEMA_NAME(p.major_id)
                                         WHEN 6 THEN TYPE_NAME(p.major_id) ELSE N'' END,
                            ISNULL(COL_NAME(p.major_id, p.minor_id), N'')
                     FROM sys.database_permissions p
                     WHERE USER_NAME(p.grantee_principal_id) IN (N'dp_app', N'dp_platform', N'dp_relay', N'dp_migrator')
                     ORDER BY 1, 2, 5, 6, 4, 3
                     """,
                 })
        {
            var rows = await Db.QueryAsync(sql.AdminConnectionString, query);
            parts.Add(string.Join("\n", rows.Select(r => string.Join("|", r))));
        }

        return string.Join("\n---\n", parts);
    }

    [Fact]
    public async Task Reapplying_repeatables_leaves_routines_predicates_and_permissions_identical()
    {
        var fresh = await SnapshotAsync();
        Assert.Contains("security.usp_ApplyGrants", fresh);
        Assert.Contains("dp_app|1|G|EXECUTE", fresh);
        Assert.Contains("dp_platform|1|G|EXECUTE|web.usp_VerifySiteDomain", fresh);
        Assert.Contains("platform.trg_User_InsertGuard|False|False|INSERT|True|False", fresh);

        // Exactly what a deploy does on an existing database (MigrateAsync re-applies every repeatable), done twice.
        await DatabaseMigrator.MigrateAsync(sql.AdminConnectionString);
        await DatabaseMigrator.MigrateAsync(sql.AdminConnectionString);

        Assert.Equal(fresh, await SnapshotAsync());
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
            return !text.Contains($"{schema}.{name} ", StringComparison.OrdinalIgnoreCase)
                   && !text.Contains($"{schema}.[{name}]", StringComparison.OrdinalIgnoreCase)
                   && !text.Contains($"{schema}.{name}\n", StringComparison.OrdinalIgnoreCase);
        }).ToList();
        Assert.True(missing.Count == 0, "Routines not defined by any repeatable script: " + string.Join(", ", missing));
    }
}
