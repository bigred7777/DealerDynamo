using DealerPlatform.Testing;

namespace DealerPlatform.Data.Tests.Infrastructure;

/// <summary>
/// A by-name textual snapshot of a database's schema-level state: tables and columns, constraints and indexes, routine definitions,
/// trigger order, RLS predicates and the platform roles' permissions. Object ids are never included, so two databases compare.
/// </summary>
public static class SchemaSnapshot
{
    public const string Columns = """
        SELECT s.name + N'.' + t.name, c.column_id, c.name, TYPE_NAME(c.user_type_id), c.max_length, c.precision, c.scale, c.is_nullable,
               ISNULL(OBJECT_DEFINITION(c.default_object_id), N''), t.temporal_type
        FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id JOIN sys.columns c ON c.object_id = t.object_id
        WHERE t.is_ms_shipped = 0
        ORDER BY 1, 2
        """;

    public const string Constraints = """
        SELECT OBJECT_SCHEMA_NAME(o.parent_object_id) + N'.' + OBJECT_NAME(o.parent_object_id), CAST(o.type AS nvarchar(2)) COLLATE DATABASE_DEFAULT, o.name,
               ISNULL(OBJECT_DEFINITION(o.object_id), N'')
        FROM sys.objects o
        WHERE o.type IN ('C', 'F', 'PK', 'UQ') AND o.is_ms_shipped = 0
        UNION ALL
        SELECT OBJECT_SCHEMA_NAME(i.object_id) + N'.' + OBJECT_NAME(i.object_id), N'IX', i.name,
               CONCAT(i.type_desc COLLATE DATABASE_DEFAULT, N' unique=', i.is_unique, N' filter=', i.filter_definition, N' cols=',
                      (SELECT STRING_AGG(COL_NAME(ic.object_id, ic.column_id) + IIF(ic.is_included_column = 1, N'+', N''), N',')
                              WITHIN GROUP (ORDER BY ic.is_included_column, ic.key_ordinal, ic.column_id)
                       FROM sys.index_columns ic WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id))
        FROM sys.indexes i JOIN sys.objects t ON t.object_id = i.object_id
        WHERE t.type = 'U' AND t.is_ms_shipped = 0 AND i.index_id > 0
        ORDER BY 1, 2, 3
        """;

    public const string Routines = """
        SELECT OBJECT_SCHEMA_NAME(m.object_id) + N'.' + OBJECT_NAME(m.object_id), o.type, m.definition
        FROM sys.sql_modules m JOIN sys.objects o ON o.object_id = m.object_id
        WHERE o.is_ms_shipped = 0
        ORDER BY 1
        """;

    public const string Triggers = """
        SELECT OBJECT_SCHEMA_NAME(t.parent_id) + N'.' + t.name, t.is_disabled, t.is_instead_of_trigger,
               e.type_desc, e.is_first, e.is_last
        FROM sys.triggers t JOIN sys.trigger_events e ON e.object_id = t.object_id
        WHERE t.parent_class = 1 ORDER BY 1, 4
        """;

    public const string Predicates = """
        SELECT pol.name, pol.is_enabled, pol.is_schema_bound,
               OBJECT_SCHEMA_NAME(p.target_object_id) + N'.' + OBJECT_NAME(p.target_object_id),
               p.predicate_type, p.operation, p.predicate_definition
        FROM sys.security_predicates p JOIN sys.security_policies pol ON pol.object_id = p.object_id
        ORDER BY 1, 4, 5, 6
        """;

    public const string Permissions = """
        SELECT USER_NAME(p.grantee_principal_id), p.class, p.state COLLATE DATABASE_DEFAULT, p.permission_name COLLATE DATABASE_DEFAULT,
               CASE p.class WHEN 1 THEN OBJECT_SCHEMA_NAME(p.major_id) + N'.' + OBJECT_NAME(p.major_id)
                            WHEN 3 THEN SCHEMA_NAME(p.major_id)
                            WHEN 6 THEN TYPE_NAME(p.major_id) ELSE N'' END,
               ISNULL(COL_NAME(p.major_id, p.minor_id), N'')
        FROM sys.database_permissions p
        WHERE USER_NAME(p.grantee_principal_id) IN (N'dp_app', N'dp_platform', N'dp_relay', N'dp_migrator', N'dp_identity', N'dp_scheduler')
        ORDER BY 1, 2, 5, 6, 4, 3
        """;

    public static Task<string> TakeAsync(string connectionString) =>
        TakeAsync(connectionString, Columns, Constraints, Routines, Triggers, Predicates, Permissions);

    public static async Task<string> TakeAsync(string connectionString, params string[] queries)
    {
        var parts = new List<string>();
        foreach (var query in queries)
        {
            var rows = await Db.QueryAsync(connectionString, query);
            parts.Add(string.Join("\n", rows.Select(r => string.Join("|", r))));
        }

        return string.Join("\n---\n", parts);
    }
}
