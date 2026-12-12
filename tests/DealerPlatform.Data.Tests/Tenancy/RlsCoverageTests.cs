using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Web;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

[Collection("sql")]
public class RlsCoverageTests(SqlServerFixture sql)
{
    private const string Tenant = "fn_TenantPredicate";
    private const string Relay = "fn_TenantOrRelayPredicate";
    private const string Platform = "fn_TenantOrPlatformPredicate";

    // sys.security_predicates.operation: NULL = filter, 1 = AFTER INSERT, 2 = AFTER UPDATE, 3 = BEFORE UPDATE, 4 = BEFORE DELETE.
    private sealed record Pred(int Type, int? Operation, string Definition)
    {
        public override string ToString() => $"{(Type == 0 ? "FILTER" : "BLOCK")}/{Operation?.ToString() ?? "-"} {Definition}";
    }

    private static string Def(string function, string column) => $"([security].[{function}]([{column}]))";

    private static Pred Filter(string fn, string col) => new(0, null, Def(fn, col));
    private static Pred Block(int op, string fn, string col) => new(1, op, Def(fn, col));

    private static IEnumerable<Pred> FourOf(string fn, string col) =>
        [Filter(fn, col), Block(1, fn, col), Block(2, fn, col), Block(4, fn, col)];

    /// <summary>The predicates a table must carry, per the brief.</summary>
    private static HashSet<Pred> Expected(string schema, string table, int temporalType)
    {
        if (schema == "platform" && table == "Tenant")
            return [Filter(Platform, "Id"), Block(1, Tenant, "Id"), Block(2, Tenant, "Id"), Block(4, Tenant, "Id")];
        if (schema == "platform" && table is "OutboxMessage" or "InboxMessage")
            return [.. FourOf(Relay, "TenantId")];
        if (temporalType == 1)
            return [Filter(Tenant, "TenantId")];
        return [.. FourOf(Tenant, "TenantId")];
    }

    /// <summary>Every table that must be covered: has a TenantId column (any schema), or is platform.Tenant; minus exclusions.</summary>
    private const string TablesSql = """
        SELECT s.name, t.name, t.temporal_type, t.object_id
        FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
        WHERE t.is_ms_shipped = 0
          AND (EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = t.object_id AND c.name = N'TenantId')
               OR (s.name = N'platform' AND t.name = N'Tenant'))
          AND NOT EXISTS (SELECT 1 FROM security.RlsExclusion e WHERE e.SchemaName = s.name AND e.TableName = t.name)
        ORDER BY s.name, t.name;
        """;

    private const string PredicatesSql = """
        SELECT p.target_object_id, p.predicate_type, p.operation, p.predicate_definition, pol.name, pol.is_enabled, pol.is_schema_bound
        FROM sys.security_predicates p JOIN sys.security_policies pol ON pol.object_id = p.object_id;
        """;

    [Fact]
    public async Task Every_tenant_table_has_correct_predicates()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var tables = await Db.QueryAsync(conn, TablesSql);
        var predicates = (await Db.QueryAsync(conn, PredicatesSql))
            .ToLookup(r => (int)r[0]!);

        Assert.Contains(tables, t => (string)t[0]! == "platform" && (string)t[1]! == "Rooftop");
        Assert.Contains(tables, t => (string)t[0]! == "platform" && (string)t[1]! == "Tenant");

        var problems = new List<string>();
        foreach (var t in tables)
        {
            var (schema, table, temporal, id) = ((string)t[0]!, (string)t[1]!, Convert.ToInt32(t[2]), (int)t[3]!);
            var rows = predicates[id].ToList();
            var actual = rows.Select(r => new Pred(Convert.ToInt32(r[1]), r[2] is null ? null : Convert.ToInt32(r[2]), (string)r[3]!)).ToHashSet();
            var expected = Expected(schema, table, temporal);
            if (!actual.SetEquals(expected) || rows.Count != expected.Count)
                problems.Add($"{schema}.{table}: expected [{string.Join("; ", expected)}] but found [{string.Join("; ", actual)}]");
            foreach (var r in rows)
            {
                if ((string)r[4]! != $"TenantPolicy_{schema}")
                    problems.Add($"{schema}.{table}: predicate in policy {r[4]}, expected TenantPolicy_{schema}");
                if (!(bool)r[5]!)
                    problems.Add($"{schema}.{table}: policy {r[4]} is disabled");
                if (!(bool)r[6]!)
                    problems.Add($"{schema}.{table}: policy {r[4]} is not schema-bound");
            }
        }

        Assert.True(problems.Count == 0, "RLS coverage mismatches:\n" + string.Join("\n", problems));
    }

    [Fact]
    public async Task Excluded_routing_tables_have_no_predicates_and_are_proc_only()
    {
        var rows = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT e.SchemaName, e.TableName, ta.AppAccess,
                   (SELECT COUNT(*) FROM sys.security_predicates p WHERE p.target_object_id = t.object_id)
            FROM security.RlsExclusion e
            JOIN sys.schemas s ON s.name = e.SchemaName
            JOIN sys.tables t ON t.schema_id = s.schema_id AND t.name = e.TableName
            LEFT JOIN security.TableAccess ta ON ta.SchemaName = e.SchemaName AND ta.TableName = e.TableName;
            """);
        Assert.Contains(rows, r => (string)r[0]! == "platform" && (string)r[1]! == "IdentityRoute");
        foreach (var r in rows)
        {
            Assert.True((string?)r[2] == "ProcOnly", $"{r[0]}.{r[1]} is excluded from RLS but TableAccess is '{r[2]}'");
            Assert.True((int)r[3]! == 0, $"{r[0]}.{r[1]} is excluded from RLS but has predicates");
        }

        var seeded = (await Db.QueryAsync(sql.AdminConnectionString,
                "SELECT SchemaName + '.' + TableName FROM security.RlsExclusion"))
            .Select(r => (string)r[0]!).Order().ToArray();
        // The pre-tenant routing tables, the account store's invites (read by dp_identity before any tenant is known), the
        // cross-tenant job queue (claimed by dp_scheduler; dp_app schedules through procedures that take the tenant from SESSION_CONTEXT)
        // and the staff support inbox (chat plan Task 1: listed by dp_platform, touched by dp_app, each only through a procedure).
        Assert.Equal(["chat.SupportInbox", "identity.Invite", "integration.InboundRoute", "integration.ProviderWebhookRoute", "platform.IdentityRoute", "platform.ScheduledJob",
            "web.HostnameRoute"], seeded);
    }

    [Fact]
    public async Task Every_ef_tenant_entity_maps_to_a_covered_table()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        // A table counts as covered on a column when its FILTER predicate in its schema's tenant policy uses that column.
        var filters = (await Db.QueryAsync(conn, """
                SELECT s.name, t.name, p.predicate_definition
                FROM sys.security_predicates p
                JOIN sys.security_policies pol ON pol.object_id = p.object_id AND pol.is_enabled = 1
                JOIN sys.tables t ON t.object_id = p.target_object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE p.predicate_type = 0 AND pol.name = N'TenantPolicy_' + s.name;
                """))
            .ToDictionary(r => ((string)r[0]!, (string)r[1]!), r => (string)r[2]!);
        var excluded = (await Db.QueryAsync(conn, "SELECT SchemaName, TableName FROM security.RlsExclusion"))
            .Select(r => ((string)r[0]!, (string)r[1]!)).ToHashSet();

        await using var db = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString);
        var problems = new List<string>();
        foreach (var e in db.Model.GetEntityTypes())
        {
            var key = (e.GetSchema() ?? "dbo", e.GetTableName()!);
            var name = $"{e.ClrType.Name} -> {key.Item1}.{key.Item2}";
            var clr = e.ClrType;
            if (excluded.Contains(key))
            {
                // Routing tables: deliberately outside RLS, reachable only through procedures (checked in GrantTests).
                if (clr != typeof(IdentityRoute) && clr != typeof(HostnameRoute) && clr != typeof(InboundRoute) && clr != typeof(ProviderWebhookRoute))
                    problems.Add($"{name}: in RlsExclusion but not a known routing table");
                if (filters.ContainsKey(key))
                    problems.Add($"{name}: excluded but has a filter predicate");
            }
            else if (typeof(TenantEntity).IsAssignableFrom(clr))
            {
                var expected = Def(clr == typeof(OutboxMessage) || clr == typeof(InboxMessage) ? Relay : Tenant, "TenantId");
                if (!filters.TryGetValue(key, out var def) || def != expected)
                    problems.Add($"{name}: tenant entity not covered on TenantId (found {def ?? "none"})");
            }
            else if (clr == typeof(Tenant))
            {
                if (!filters.TryGetValue(key, out var def) || def != Def(Platform, "Id"))
                    problems.Add($"{name}: Tenant not covered on Id (found {def ?? "none"})");
            }
            else if (typeof(Entity).IsAssignableFrom(clr) && e.FindProperty("TenantId") is null)
            {
                // Global reference table: no tenant column, no RLS.
                if (filters.ContainsKey(key))
                    problems.Add($"{name}: global table unexpectedly under RLS");
            }
            else
            {
                problems.Add($"{name}: unclassified entity type; derive from TenantEntity, or classify it in this test");
            }
        }

        Assert.True(problems.Count == 0, "EF/RLS mismatches:\n" + string.Join("\n", problems));
    }

    /// <summary>
    /// The tables Plan 3 (CRM backend) added. Every other crm.* table came with Plan 1's schema; the test below also takes every crm.*
    /// table from the EF model, so a later table is held to the same rule without editing this list.
    /// </summary>
    private static readonly (string Schema, string Table)[] Plan3TenantTables =
    [
        ("crm", "LeadRoutingRule"), ("crm", "LeadRoutingCursor"), ("crm", "InboundFailure"), ("crm", "PossibleRevocation"), ("crm", "SystemSmsRequest"),
    ];

    /// <summary>
    /// Plan 3 Task 18: the isolation suite enumerates the database (<see cref="TablesSql"/>, the set <see cref="Every_tenant_table_has_correct_predicates"/>
    /// checks) and the EF model (<see cref="Every_ef_tenant_entity_maps_to_a_covered_table"/>). This proves the tables this plan added are in
    /// both enumerations, carry the four tenant predicates, and that the one deliberate exception, the cross-tenant job queue
    /// <c>platform.ScheduledJob</c>, is closed to dp_app instead: outside the EF model, ProcOnly, and SELECT (and every write) denied.
    /// </summary>
    [Fact]
    public async Task Isolation_suite_covers_new_tables()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var enumerated = (await Db.QueryAsync(conn, TablesSql)).ToDictionary(r => ((string)r[0]!, (string)r[1]!), r => (int)r[3]!);

        await using var db = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString);
        var model = db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null)
            .Select(e => (Schema: e.GetSchema() ?? "dbo", Table: e.GetTableName()!, e.ClrType)).ToList();
        var crmFromModel = model.Where(m => m.Schema == "crm").Select(m => (m.Schema, m.Table)).ToHashSet();
        Assert.True(crmFromModel.Count >= 30, $"expected the CRM model, found {crmFromModel.Count} crm tables");

        var problems = new List<string>();
        foreach (var t in Plan3TenantTables)
        {
            if (!crmFromModel.Contains(t))
                problems.Add($"{t.Schema}.{t.Table}: not in the EF model");
        }

        foreach (var t in crmFromModel.Union(Plan3TenantTables).Order())
        {
            if (!enumerated.TryGetValue(t, out var objectId))
            {
                problems.Add($"{t.Schema}.{t.Table}: not enumerated by the isolation suite (no TenantId column, or excluded from RLS)");
                continue;
            }

            var actual = (await Db.QueryAsync(conn,
                    "SELECT predicate_type, operation, predicate_definition FROM sys.security_predicates WHERE target_object_id = @id", ("@id", objectId)))
                .Select(r => new Pred(Convert.ToInt32(r[0]), r[1] is null ? null : Convert.ToInt32(r[1]), (string)r[2]!)).ToHashSet();
            var temporal = Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT temporal_type FROM sys.tables WHERE object_id = @id", ("@id", objectId)));
            if (!actual.SetEquals(Expected(t.Schema, t.Table, temporal)))
                problems.Add($"{t.Schema}.{t.Table}: predicates [{string.Join("; ", actual)}]");
        }

        // The job queue: deliberately outside RLS (dp_scheduler claims across tenants), so it must be unreachable for dp_app.
        Assert.DoesNotContain(model, m => m.Schema == "platform" && m.Table == "ScheduledJob");
        Assert.False(enumerated.ContainsKey(("platform", "ScheduledJob")));
        Assert.Equal("ProcOnly", await Db.ScalarAsync(conn,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'platform' AND TableName = N'ScheduledJob'"));
        Assert.True(problems.Count == 0, "Isolation suite gaps:\n" + string.Join("\n", problems));

        var (tenant, _) = await TestData.SeedTenantAsync(sql, "Iso " + Guid.NewGuid().ToString("N")[..10]);
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenant);
        foreach (var statement in new[]
                 {
                     "SELECT COUNT(*) FROM platform.ScheduledJob",
                     "SELECT TOP (1) RefId FROM platform.ScheduledJob WHERE TenantId = @t",
                     "UPDATE platform.ScheduledJob SET DueAt = DueAt WHERE TenantId = @t",
                     "DELETE FROM platform.ScheduledJob WHERE TenantId = @t",
                 })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app, statement, ("@t", tenant)));
            Assert.True(Db.IsPermissionDenied(e), $"{statement}: expected permission denied, got {e.Number}: {e.Message}");
        }
    }

    /// <summary>
    /// The tables Plan 4 (real SMS and email delivery) added, from its migrations since 0464843. Every one but the pre-tenant webhook route
    /// table carries the four tenant predicates; <see cref="ProcOnlyPlan4Tables"/> are also closed to dp_app (see the test below).
    /// </summary>
    private static readonly (string Schema, string Table)[] Plan4TenantTables =
    [
        ("platform", "TenantEntitlement"),
        ("integration", "ProviderConnection"), ("integration", "ProviderConnectionSecret"), ("integration", "ProviderSender"),
        ("integration", "MessagingOnboarding"), ("integration", "MessagingBusinessProfile"), ("integration", "MessagingSlug"),
        ("integration", "ProviderEventReceipt"),
        ("crm", "MessageUsage"), ("crm", "ConsentEvidence"), ("crm", "ThirdPartyConsentSource"),
    ];

    /// <summary>Plan 4's ProcOnly tables (spec 7.3): the encrypted connection secrets (under RLS) and the pre-tenant webhook routes (outside it).</summary>
    private static readonly (string Schema, string Table, string[] Procedures)[] ProcOnlyPlan4Tables =
    [
        ("integration", "ProviderConnectionSecret", ["usp_GetProviderConnectionSecret", "usp_PutProviderConnectionSecret"]),
        ("integration", "ProviderWebhookRoute", ["usp_CreateProviderWebhookRoute", "usp_GetProviderWebhookRouteKey", "usp_ResolveProviderWebhook"]),
    ];

    /// <summary>
    /// Plan 4 Task 15: the isolation suite covers every table Plan 4 added. Each is in the EF model and in the database enumeration, with the four
    /// tenant predicates in its schema's policy (the webhook route table is instead a known RLS exclusion). <c>ProviderConnectionSecret</c> and
    /// <c>ProviderWebhookRoute</c> are ProcOnly: dp_app may not read or write them directly (SELECT, INSERT, UPDATE and DELETE denied), dp_app holds
    /// EXECUTE on their procedures, and those manifest procedures are the only code in the database that reads or writes them. dp_platform has no
    /// access to the secrets either (spec 7.3: no dp_platform grant).
    /// </summary>
    [Fact]
    public async Task Isolation_suite_covers_plan4_tables()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var enumerated = (await Db.QueryAsync(conn, TablesSql)).ToDictionary(r => ((string)r[0]!, (string)r[1]!), r => (int)r[3]!);
        await using var db = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString);
        var model = db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null)
            .Select(e => (Schema: e.GetSchema() ?? "dbo", Table: e.GetTableName()!)).ToHashSet();

        var problems = new List<string>();
        foreach (var t in Plan4TenantTables)
        {
            if (!model.Contains(t))
                problems.Add($"{t.Schema}.{t.Table}: not in the EF model");
            if (!enumerated.TryGetValue(t, out var objectId))
            {
                problems.Add($"{t.Schema}.{t.Table}: not enumerated by the isolation suite (no TenantId column, or excluded from RLS)");
                continue;
            }

            var actual = (await Db.QueryAsync(conn,
                    "SELECT predicate_type, operation, predicate_definition FROM sys.security_predicates WHERE target_object_id = @id", ("@id", objectId)))
                .Select(r => new Pred(Convert.ToInt32(r[0]), r[1] is null ? null : Convert.ToInt32(r[1]), (string)r[2]!)).ToHashSet();
            if (!actual.SetEquals(Expected(t.Schema, t.Table, temporalType: 0)))
                problems.Add($"{t.Schema}.{t.Table}: predicates [{string.Join("; ", actual)}]");
        }

        // No Plan 4 table is missing from the list: every integration.* table with a TenantId column is either listed or came with Plan 1-3.
        var plan4Integration = Plan4TenantTables.Where(t => t.Schema == "integration").ToHashSet();
        var earlierIntegration = new HashSet<(string, string)>
        {
            ("integration", "InboundAddress"), ("integration", "ExternalReference"), ("integration", "IntegrationConnection"),
            ("integration", "IntegrationLog"), ("integration", "IntegrationRun"),
        };
        foreach (var t in enumerated.Keys.Where(k => k.Item1 == "integration"))
        {
            if (!plan4Integration.Contains(t) && !earlierIntegration.Contains(t))
                problems.Add($"{t.Item1}.{t.Item2}: an integration table this test does not classify (add it to Plan4TenantTables)");
        }

        // The webhook routes: outside RLS on purpose (resolved before any tenant is known), so outside the enumeration.
        Assert.False(enumerated.ContainsKey(("integration", "ProviderWebhookRoute")));
        Assert.Contains(("integration", "ProviderWebhookRoute"), model);
        Assert.True(problems.Count == 0, "Plan 4 isolation gaps:\n" + string.Join("\n", problems));

        var (tenant, _) = await TestData.SeedTenantAsync(sql, "Iso4 " + Guid.NewGuid().ToString("N")[..10]);
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenant);
        await using var platformLogin = await Db.OpenAsync(sql.PlatformConnectionString, tenant);
        foreach (var (schema, table, procedures) in ProcOnlyPlan4Tables)
        {
            Assert.Equal("ProcOnly", await Db.ScalarAsync(conn,
                "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = @s AND TableName = @t", ("@s", schema), ("@t", table)));
            foreach (var statement in new[]
                     {
                         $"SELECT COUNT(*) FROM {schema}.{table}",
                         $"SELECT TOP (1) TenantId FROM {schema}.{table} WHERE TenantId = @t",
                         $"UPDATE {schema}.{table} SET TenantId = TenantId WHERE TenantId = @t",
                         $"DELETE FROM {schema}.{table} WHERE TenantId = @t",
                     })
            {
                var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app, statement, ("@t", tenant)));
                Assert.True(Db.IsPermissionDenied(e), $"dp_app {statement}: expected permission denied, got {e.Number}: {e.Message}");
            }

            var insert = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app,
                $"INSERT {schema}.{table} (TenantId) VALUES (@t)", ("@t", tenant)));
            Assert.True(Db.IsPermissionDenied(insert), $"dp_app INSERT {schema}.{table}: expected permission denied, got {insert.Number}: {insert.Message}");

            // The procedures are the access path: dp_app may execute each, and they are exactly the manifest's procedures that touch the table.
            foreach (var procedure in procedures)
            {
                Assert.Equal(1, await Db.ScalarAsync(app, "SELECT HAS_PERMS_BY_NAME(@p, 'OBJECT', 'EXECUTE')", ("@p", $"{schema}.{procedure}")));
                Assert.Equal(1, await Db.ScalarAsync(conn,
                    "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = @s AND ProcName = @p", ("@s", schema), ("@p", procedure)));
            }

            var touching = (await Db.QueryAsync(conn, """
                    SELECT DISTINCT OBJECT_SCHEMA_NAME(d.referencing_id) + N'.' + OBJECT_NAME(d.referencing_id)
                    FROM sys.sql_expression_dependencies d
                    WHERE d.referenced_id = OBJECT_ID(@table) AND OBJECTPROPERTY(d.referencing_id, 'IsProcedure') = 1
                    """, ("@table", $"{schema}.{table}")))
                .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(procedures.Select(p => $"{schema}.{p}").Order(StringComparer.Ordinal).ToArray(), touching);
        }

        // dp_platform holds nothing on the secrets: no table access, and the read procedure is denied to it.
        var platformSelect = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(platformLogin, "SELECT COUNT(*) FROM integration.ProviderConnectionSecret"));
        Assert.True(Db.IsPermissionDenied(platformSelect), $"dp_platform SELECT: expected permission denied, got {platformSelect.Number}");
        Assert.Equal(0, await Db.ScalarAsync(platformLogin, "SELECT HAS_PERMS_BY_NAME(N'integration.usp_GetProviderConnectionSecret', 'OBJECT', 'EXECUTE')"));
    }

    /// <summary>The tenant tables the chat plan (Plan 8) added. Its fourth table, chat.SupportInbox, is a deliberate RLS exclusion.</summary>
    private static readonly (string Schema, string Table)[] Plan8TenantTables =
    [
        ("chat", "Thread"), ("chat", "ThreadMember"), ("chat", "Message"),
    ];

    /// <summary>Chat plan Task 1: each chat tenant table carries the four tenant predicates in TenantPolicy_chat.</summary>
    [Fact]
    public async Task Chat_tables_are_covered_by_tenant_policies()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        foreach (var (schema, table) in Plan8TenantTables)
        {
            var rows = await Db.QueryAsync(conn, """
                SELECT p.predicate_type, p.operation, p.predicate_definition, pol.name, pol.is_enabled, pol.is_schema_bound
                FROM sys.security_predicates p JOIN sys.security_policies pol ON pol.object_id = p.object_id
                WHERE p.target_object_id = OBJECT_ID(@t)
                """, ("@t", $"{schema}.{table}"));
            var actual = rows.Select(r => new Pred(Convert.ToInt32(r[0]), r[1] is null ? null : Convert.ToInt32(r[1]), (string)r[2]!)).ToHashSet();
            Assert.True(actual.SetEquals(FourOf(Tenant, "TenantId")) && rows.Count == 4, $"{schema}.{table}: [{string.Join("; ", actual)}]");
            Assert.All(rows, r =>
            {
                Assert.Equal("TenantPolicy_chat", (string)r[3]!);
                Assert.True((bool)r[4]!);
                Assert.True((bool)r[5]!);
            });
        }

        // Row-level security in action: another dealership's thread is invisible and cannot be written into.
        var (a, _) = await TestData.SeedTenantAsync(sql, "ChatRls " + Guid.NewGuid().ToString("N")[..10]);
        var (b, _) = await TestData.SeedTenantAsync(sql, "ChatRls " + Guid.NewGuid().ToString("N")[..10]);
        var thread = new ChatThread { TenantId = a, Kind = ChatThreadKind.Support };
        await using (var db = TenantScope.Create(sql, a))
        {
            db.Add(thread);
            await db.SaveChangesAsync();
        }

        await using var other = await Db.OpenAsync(sql.AppConnectionString, b);
        Assert.Equal(0, await Db.ScalarAsync(other, "SELECT COUNT(*) FROM chat.Thread WHERE Id = @id", ("@id", thread.Id)));
        Assert.Equal(0, await Db.ExecAsync(other, "UPDATE chat.Thread SET LastSeq = 9 WHERE Id = @id", ("@id", thread.Id)));
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(other,
            "INSERT chat.Thread (Id, TenantId, Kind, DirectKey, LastSeq, LastDealerSeq, LastStaffSeq, CreatedAt, UpdatedAt) VALUES (NEWID(), @a, N'Direct', @k, 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME())",
            ("@a", a), ("@k", ChatThread.DirectKeyFor(Guid.NewGuid(), Guid.NewGuid()))));
        Assert.True(Db.IsBlockPredicate(e), $"expected the block predicate, got {e.Number}: {e.Message}");
    }

    /// <summary>
    /// Chat plan Task 1: the isolation suite covers every table the chat plan added. The three tenant tables are in the EF model and in the
    /// database enumeration with the four tenant predicates; no other chat table carries a TenantId but chat.SupportInbox, which is
    /// outside RLS on purpose (staff list every dealership's row) and so closed to dp_app instead: outside the EF model, ProcOnly (SELECT and
    /// every write denied), and read or written only by its two procedures.
    /// </summary>
    [Fact]
    public async Task Isolation_suite_covers_plan8_tables()
    {
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString);
        var enumerated = (await Db.QueryAsync(conn, TablesSql)).ToDictionary(r => ((string)r[0]!, (string)r[1]!), r => (int)r[3]!);
        await using var db = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString);
        var model = db.Model.GetEntityTypes().Where(e => e.GetTableName() is not null)
            .Select(e => (Schema: e.GetSchema() ?? "dbo", Table: e.GetTableName()!)).ToHashSet();

        var problems = new List<string>();
        foreach (var t in Plan8TenantTables)
        {
            if (!model.Contains(t))
                problems.Add($"{t.Schema}.{t.Table}: not in the EF model");
            if (!enumerated.TryGetValue(t, out var objectId))
            {
                problems.Add($"{t.Schema}.{t.Table}: not enumerated by the isolation suite (no TenantId column, or excluded from RLS)");
                continue;
            }

            var actual = (await Db.QueryAsync(conn,
                    "SELECT predicate_type, operation, predicate_definition FROM sys.security_predicates WHERE target_object_id = @id", ("@id", objectId)))
                .Select(r => new Pred(Convert.ToInt32(r[0]), r[1] is null ? null : Convert.ToInt32(r[1]), (string)r[2]!)).ToHashSet();
            if (!actual.SetEquals(Expected(t.Schema, t.Table, temporalType: 0)))
                problems.Add($"{t.Schema}.{t.Table}: predicates [{string.Join("; ", actual)}]");
        }

        // Every chat table with a TenantId column is classified: listed above, or the inbox.
        var chatTenantTables = (await Db.QueryAsync(conn, """
                SELECT t.name FROM sys.tables t
                WHERE t.schema_id = SCHEMA_ID(N'chat') AND EXISTS (SELECT 1 FROM sys.columns c WHERE c.object_id = t.object_id AND c.name = N'TenantId')
                """))
            .Select(r => ("chat", (string)r[0]!));
        foreach (var t in chatTenantTables)
            if (!Plan8TenantTables.Contains(t) && t != ("chat", "SupportInbox"))
                problems.Add($"{t.Item1}.{t.Item2}: a chat table this test does not classify (add it to Plan8TenantTables)");
        Assert.True(problems.Count == 0, "Plan 8 isolation gaps:\n" + string.Join("\n", problems));

        Assert.DoesNotContain(("chat", "SupportInbox"), model);
        Assert.False(enumerated.ContainsKey(("chat", "SupportInbox")));
        Assert.Equal("ProcOnly", await Db.ScalarAsync(conn,
            "SELECT AppAccess FROM security.TableAccess WHERE SchemaName = N'chat' AND TableName = N'SupportInbox'"));

        var (tenant, _) = await TestData.SeedTenantAsync(sql, "Iso8 " + Guid.NewGuid().ToString("N")[..10]);
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenant);
        foreach (var statement in new[]
                 {
                     "SELECT COUNT(*) FROM chat.SupportInbox",
                     "SELECT TOP (1) WaitingSince FROM chat.SupportInbox WHERE TenantId = @t",
                     "INSERT chat.SupportInbox (TenantId, LastMessageAt) VALUES (@t, SYSUTCDATETIME())",
                     "UPDATE chat.SupportInbox SET WaitingSince = NULL WHERE TenantId = @t",
                     "DELETE FROM chat.SupportInbox WHERE TenantId = @t",
                 })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app, statement, ("@t", tenant)));
            Assert.True(Db.IsPermissionDenied(e), $"dp_app {statement}: expected permission denied, got {e.Number}: {e.Message}");
        }

        // The procedures are the only database code that reads or writes it; dp_app may run the touch procedure only.
        var touching = (await Db.QueryAsync(conn, """
                SELECT DISTINCT OBJECT_SCHEMA_NAME(d.referencing_id) + N'.' + OBJECT_NAME(d.referencing_id)
                FROM sys.sql_expression_dependencies d
                WHERE d.referenced_id = OBJECT_ID(N'chat.SupportInbox')
                """))
            .Select(r => (string)r[0]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["chat.usp_ListSupportInbox", "chat.usp_TouchSupportInbox"], touching);
        Assert.Equal(1, await Db.ScalarAsync(app, "SELECT HAS_PERMS_BY_NAME(N'chat.usp_TouchSupportInbox', 'OBJECT', 'EXECUTE')"));
        Assert.Equal(0, await Db.ScalarAsync(app, "SELECT HAS_PERMS_BY_NAME(N'chat.usp_ListSupportInbox', 'OBJECT', 'EXECUTE')"));
    }

    private const string SnapshotSql = """
        SELECT pol.name, pol.is_enabled, pol.is_schema_bound, CONVERT(varchar(30), pol.modify_date, 126),
               p.target_object_id, p.predicate_type, ISNULL(p.operation, -1), p.predicate_definition
        FROM sys.security_policies pol LEFT JOIN sys.security_predicates p ON p.object_id = pol.object_id
        ORDER BY pol.name, p.target_object_id, p.predicate_type, p.operation;
        """;

    private async Task<string> SnapshotAsync() =>
        string.Join("\n", (await Db.QueryAsync(sql.AdminConnectionString, SnapshotSql)).Select(r => string.Join("|", r)));

    [Fact]
    public async Task Rebuild_is_idempotent()
    {
        var before = await SnapshotAsync();
        Assert.NotEmpty(before);
        await Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_RebuildTenantPolicies;");
        var after = await SnapshotAsync();
        Assert.Equal(before, after); // includes modify_date: a second run issues no DDL
    }

    private async Task CountPredicatesAsync(string table, int expected)
    {
        var n = (int)(await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.security_predicates WHERE target_object_id = OBJECT_ID(@t)", ("@t", table)))!;
        Assert.Equal(expected, n);
    }

    private async Task DropTestTableAsync(string table)
    {
        await Db.ExecAsync(sql.AdminConnectionString, $"""
            IF OBJECT_ID(N'platform.{table}') IS NOT NULL
            BEGIN
                EXEC security.usp_RemoveTableFromPolicies @Schema = N'platform', @Table = N'{table}';
                DROP TABLE platform.[{table}];
            END
            """);
    }

    [Fact]
    public async Task Failed_rebuild_leaves_policies_intact()
    {
        var before = await SnapshotAsync();
        try
        {
            // The good table sorts first, so a non-atomic rebuild would already have added its predicates.
            await Db.ExecAsync(sql.AdminConnectionString, """
                CREATE TABLE platform.AaaRlsGoodTest (Id int NOT NULL PRIMARY KEY, TenantId uniqueidentifier NOT NULL);
                CREATE TABLE platform.ZzzRlsBadTypeTest (Id int NOT NULL PRIMARY KEY, TenantId int NOT NULL);
                """);

            await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_RebuildTenantPolicies;"));

            Assert.Equal(before, await SnapshotAsync());
            await CountPredicatesAsync("platform.AaaRlsGoodTest", 0);
            await CountPredicatesAsync("platform.ZzzRlsBadTypeTest", 0);
            await CountPredicatesAsync("platform.Rooftop", 4);
        }
        finally
        {
            await DropTestTableAsync("ZzzRlsBadTypeTest");
            await DropTestTableAsync("AaaRlsGoodTest");
        }
    }

    [Fact]
    public async Task New_tenant_table_is_covered_by_rebuild_and_removable()
    {
        try
        {
            await Db.ExecAsync(sql.AdminConnectionString,
                "CREATE TABLE platform.RlsNewTableTest (Id int NOT NULL PRIMARY KEY, TenantId uniqueidentifier NOT NULL);");
            await Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_RebuildTenantPolicies;");
            await CountPredicatesAsync("platform.RlsNewTableTest", 4);

            await Db.ExecAsync(sql.AdminConnectionString,
                "EXEC security.usp_RemoveTableFromPolicies @Schema = N'platform', @Table = N'RlsNewTableTest';");
            await CountPredicatesAsync("platform.RlsNewTableTest", 0);
            await Db.ExecAsync(sql.AdminConnectionString, "DROP TABLE platform.RlsNewTableTest;");
            await CountPredicatesAsync("platform.Rooftop", 4);
        }
        finally
        {
            await DropTestTableAsync("RlsNewTableTest");
        }
    }

    [Fact]
    public async Task Rebuild_rejects_tenant_table_outside_known_schemas()
    {
        var before = await SnapshotAsync();
        try
        {
            await Db.ExecAsync(sql.AdminConnectionString,
                "CREATE TABLE dbo.RlsStrayTenantTable (Id int NOT NULL PRIMARY KEY, TenantId uniqueidentifier NOT NULL);");
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_RebuildTenantPolicies;"));
            Assert.Contains("RlsStrayTenantTable", e.Message);
            Assert.Equal(before, await SnapshotAsync());
        }
        finally
        {
            await Db.ExecAsync(sql.AdminConnectionString, "DROP TABLE IF EXISTS dbo.RlsStrayTenantTable;");
        }
    }
}
