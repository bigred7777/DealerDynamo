using System.Data.SqlTypes;
using DealerPlatform.Data.Chat;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sql;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace DealerPlatform.Data.Tests.Chat;

/// <summary>Chat plan Task 1: the chat schema's constraints, the support inbox procedures and the chat.support backfill.</summary>
[Collection("sql")]
public class ChatSchemaTests(SqlServerFixture sql)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static SqlException SqlError(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    /// <summary>2601: duplicate key in a unique index; 2627: in a unique constraint.</summary>
    private static bool IsUniqueViolation(SqlException e) => e.Number is 2601 or 2627;

    private async Task<Guid> AddUserAsync(Guid tenant)
    {
        await using var db = As(tenant);
        var user = new User { TenantId = tenant, Email = Unique() + "@example.com", DisplayName = "Chat user", Status = UserStatus.Active };
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task<Guid> AddThreadAsync(Guid tenant, ChatThreadKind kind, string? directKey = null)
    {
        await using var db = As(tenant);
        var thread = new ChatThread { TenantId = tenant, Kind = kind, DirectKey = directKey };
        db.Add(thread);
        await db.SaveChangesAsync();
        return thread.Id;
    }

    private static ChatMessage UserMessage(Guid tenant, Guid thread, Guid user, long seq, Guid clientId) => new()
    {
        TenantId = tenant, ThreadId = thread, Seq = seq, SenderKind = ChatSenderKind.User, SenderUserId = user, Body = "Hello",
        SentAt = DateTime.UtcNow, ClientMessageId = clientId,
    };

    [Fact]
    public async Task A_dealership_has_at_most_one_support_thread()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        await AddThreadAsync(t, ChatThreadKind.Support);

        var e = await Assert.ThrowsAsync<DbUpdateException>(() => AddThreadAsync(t, ChatThreadKind.Support));
        Assert.True(IsUniqueViolation(SqlError(e)), SqlError(e).Message);

        var (other, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());

        // A support thread has no direct key, and a direct thread needs a full one (CK_Thread_Kind).
        var withKey = await Assert.ThrowsAsync<DbUpdateException>(() =>
            AddThreadAsync(other, ChatThreadKind.Support, ChatThread.DirectKeyFor(Guid.NewGuid(), Guid.NewGuid())));
        Assert.Equal(547, SqlError(withKey).Number);
        var withoutKey = await Assert.ThrowsAsync<DbUpdateException>(() => AddThreadAsync(other, ChatThreadKind.Direct));
        Assert.Equal(547, SqlError(withoutKey).Number);
        var shortKey = await Assert.ThrowsAsync<DbUpdateException>(() => AddThreadAsync(other, ChatThreadKind.Direct, "a:b"));
        Assert.Equal(547, SqlError(shortKey).Number);

        // Another dealership has its own.
        await AddThreadAsync(other, ChatThreadKind.Support);
    }

    [Fact]
    public async Task A_direct_pair_has_at_most_one_thread()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        await AddThreadAsync(t, ChatThreadKind.Direct, ChatThread.DirectKeyFor(a, b));

        // The key is the same whichever user starts the conversation.
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => AddThreadAsync(t, ChatThreadKind.Direct, ChatThread.DirectKeyFor(b, a)));
        Assert.True(IsUniqueViolation(SqlError(e)), SqlError(e).Message);

        // A different pair, and the dealership's support thread, are fine beside it.
        await AddThreadAsync(t, ChatThreadKind.Direct, ChatThread.DirectKeyFor(a, Guid.NewGuid()));
        await AddThreadAsync(t, ChatThreadKind.Support);
    }

    [Fact]
    public async Task Direct_keys_built_by_DirectKeyFor_are_accepted_by_the_database()
    {
        // The CHECK's binary-collation order must agree with DirectKeyFor's ordinal order: 1,000 random pairs, plus a pair that SQL Server's
        // uniqueidentifier order sorts the other way round.
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        var pairs = Enumerable.Range(0, 1000).Select(_ => (Guid.NewGuid(), Guid.NewGuid()))
            .Append((new Guid("ffffffff-0000-0000-0000-000000000000"), new Guid("00000000-0000-0000-0000-ffffffffffff")))
            .ToList();
        await using (var db = As(t))
        {
            db.AddRange(pairs.Select(p => new ChatThread { TenantId = t, Kind = ChatThreadKind.Direct, DirectKey = ChatThread.DirectKeyFor(p.Item1, p.Item2) }));
            await db.SaveChangesAsync();
        }

        await using var check = As(t);
        Assert.Equal(pairs.Count, await check.Set<ChatThread>().CountAsync(x => x.Kind == ChatThreadKind.Direct));
    }

    [Fact]
    public async Task A_direct_key_not_built_by_DirectKeyFor_is_refused()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var key = ChatThread.DirectKeyFor(a, b);
        var halves = key.Split(':');

        foreach (var (label, bad) in new[]
                 {
                     ("reversed", $"{halves[1]}:{halves[0]}"),
                     ("self-pair", $"{halves[0]}:{halves[0]}"),
                     ("upper case", key.ToUpperInvariant()),
                     ("not ids", new string('z', 36) + ":" + new string('z', 36)),
                     ("other separator", halves[0] + ";" + halves[1]),
                 })
        {
            Assert.Equal(ChatThread.DirectKeyLength, bad.Length);
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => AddThreadAsync(t, ChatThreadKind.Direct, bad));
            Assert.True(SqlError(e).Number == 547, $"{label}: expected the CHECK, got {SqlError(e).Number}: {SqlError(e).Message}");
        }

        // The canonical key is accepted.
        await AddThreadAsync(t, ChatThreadKind.Direct, key);
    }

    [Fact]
    public async Task A_client_message_id_is_stored_once_per_sender_and_thread()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        var user = await AddUserAsync(t);
        var other = await AddUserAsync(t);
        var thread = await AddThreadAsync(t, ChatThreadKind.Support);
        var clientId = Guid.NewGuid();

        await using (var db = As(t))
        {
            db.Add(UserMessage(t, thread, user, 1, clientId));
            await db.SaveChangesAsync();
        }

        // The same sender resending the same client id in the same thread is refused by the database, not only by the service.
        await using (var db = As(t))
        {
            db.Add(UserMessage(t, thread, user, 2, clientId));
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(IsUniqueViolation(SqlError(e)), SqlError(e).Message);
        }

        // Staff messages (no user id) are deduplicated the same way: the null user column counts as equal.
        await using (var db = As(t))
        {
            db.Add(new ChatMessage
            {
                TenantId = t, ThreadId = thread, Seq = 2, SenderKind = ChatSenderKind.Staff, StaffSubject = "staff-1", Body = "Hi",
                SentAt = DateTime.UtcNow, ClientMessageId = clientId,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            db.Add(new ChatMessage
            {
                TenantId = t, ThreadId = thread, Seq = 3, SenderKind = ChatSenderKind.Staff, StaffSubject = "staff-1", Body = "Hi",
                SentAt = DateTime.UtcNow, ClientMessageId = clientId,
            });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(IsUniqueViolation(SqlError(e)), SqlError(e).Message);
        }

        // Another sender may use the same client id; a repeated sequence number is refused.
        await using (var db = As(t))
        {
            db.Add(UserMessage(t, thread, other, 3, clientId));
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            db.Add(UserMessage(t, thread, other, 3, Guid.NewGuid()));
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.True(IsUniqueViolation(SqlError(e)), SqlError(e).Message);
        }
    }

    [Fact]
    public async Task A_message_names_exactly_one_sender_and_has_text()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Chat " + Unique());
        var user = await AddUserAsync(t);
        var thread = await AddThreadAsync(t, ChatThreadKind.Support);

        foreach (var bad in new Func<ChatMessage, ChatMessage>[]
                 {
                     m => { m.StaffSubject = "staff-1"; return m; },                                      // user message with a staff subject
                     m => { m.SenderKind = ChatSenderKind.Staff; return m; },                             // staff message with a user id
                     m => { m.SenderKind = ChatSenderKind.Staff; m.SenderUserId = null; return m; },      // staff message with no subject
                     m => { m.SenderUserId = null; return m; },                                           // user message with no user
                     m => { m.Body = ""; return m; },                                                     // empty text
                 })
        {
            await using var db = As(t);
            db.Add(bad(UserMessage(t, thread, user, 1, Guid.NewGuid())));
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, SqlError(e).Number);
        }
    }

    /// <summary>Touches the support inbox as the app login with <paramref name="tenant"/> in the session.</summary>
    private async Task TouchAsync(Guid tenant, DateTime at, bool fromDealer)
    {
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenant);
        await Db.ExecAsync(app, "EXEC chat.usp_TouchSupportInbox @LastMessageAt = @at, @FromDealer = @d", ("@at", at), ("@d", fromDealer));
    }

    [Fact]
    public async Task Touch_inbox_writes_only_the_session_dealership()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        var atB = new DateTime(2026, 12, 9, 9, 30, 0, DateTimeKind.Utc);
        var atA = new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc);

        // B has a row first (staff reply: nothing waiting); then A is touched with other values. B's row must be untouched.
        await TouchAsync(b, atB, fromDealer: false);
        await TouchAsync(a, atA, fromDealer: true);
        var expected = new[] { (a, atA, (DateTime?)atA), (b, atB, (DateTime?)null) }.OrderBy(r => r.Item1).ToList();
        Assert.Equal(expected, await InboxAsync(a, b));

        // No tenant in the session: refused, nothing written.
        await using (var anon = await Db.OpenAsync(sql.AppConnectionString))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(anon, "EXEC chat.usp_TouchSupportInbox @LastMessageAt = @at, @FromDealer = 1", ("@at", atA)));
            Assert.Equal(50130, e.Number);
        }

        // Null arguments: refused.
        await using (var app = await Db.OpenAsync(sql.AppConnectionString, b))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(app, "EXEC chat.usp_TouchSupportInbox @LastMessageAt = NULL, @FromDealer = 1"));
            Assert.Equal(50131, e.Number);
        }

        // The procedure takes no tenant parameter at all.
        var parameters = await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT name FROM sys.parameters WHERE object_id = OBJECT_ID(N'chat.usp_TouchSupportInbox') ORDER BY parameter_id");
        Assert.Equal(["@LastMessageAt", "@FromDealer"], parameters.Select(r => (string)r[0]!));
        Assert.Equal(expected, await InboxAsync(a, b));
    }

    [Fact]
    public async Task Touch_inbox_sets_and_clears_waiting()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        var t0 = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

        // A staff reply first: a row, nothing waiting.
        await TouchAsync(t, t0, fromDealer: false);
        Assert.Equal([(t, t0, (DateTime?)null)], await InboxAsync(t));

        // The dealer writes: waiting starts.
        await TouchAsync(t, t0.AddMinutes(1), fromDealer: true);
        Assert.Equal([(t, t0.AddMinutes(1), (DateTime?)t0.AddMinutes(1))], await InboxAsync(t));

        // Staff reply: waiting ends.
        await TouchAsync(t, t0.AddMinutes(9), fromDealer: false);
        Assert.Equal([(t, t0.AddMinutes(9), (DateTime?)null)], await InboxAsync(t));
    }

    [Fact]
    public async Task A_later_touch_corrects_an_earlier_timestamp()
    {
        // Touches arrive in message order (the caller holds the support thread's lock), so the latest touch is the truth: a wrong,
        // future time from one touch does not stick.
        var (t, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        var now = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

        await TouchAsync(t, now.AddYears(1), fromDealer: false);
        await TouchAsync(t, now, fromDealer: false);
        Assert.Equal([(t, now, (DateTime?)null)], await InboxAsync(t));
    }

    [Fact]
    public async Task Waiting_follows_the_order_of_touches()
    {
        var t0 = new DateTime(2026, 12, 9, 8, 0, 0, DateTimeKind.Utc);

        // Dealer, staff, dealer: the wait started by the first message ended with the reply; it runs from the third message.
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        await TouchAsync(a, t0, fromDealer: true);
        await TouchAsync(a, t0.AddMinutes(1), fromDealer: false);
        await TouchAsync(a, t0.AddMinutes(2), fromDealer: true);
        Assert.Equal([(a, t0.AddMinutes(2), (DateTime?)t0.AddMinutes(2))], await InboxAsync(a));

        // Dealer, dealer: the dealership has been waiting since its first unanswered message.
        var (b, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        await TouchAsync(b, t0, fromDealer: true);
        await TouchAsync(b, t0.AddMinutes(5), fromDealer: true);
        Assert.Equal([(b, t0.AddMinutes(5), (DateTime?)t0)], await InboxAsync(b));
    }

    [Fact]
    public async Task List_inbox_is_refused_to_the_app_login_and_allowed_to_platform()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Inbox " + Unique());
        foreach (var t in new[] { a, b })
        {
            await using var app = await Db.OpenAsync(sql.AppConnectionString, t);
            await Db.ExecAsync(app, "EXEC chat.usp_TouchSupportInbox @LastMessageAt = @at, @FromDealer = 1", ("@at", DateTime.UtcNow));
        }

        await using (var app = await Db.OpenAsync(sql.AppConnectionString, a))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.QueryAsync(app, "EXEC chat.usp_ListSupportInbox"));
            Assert.True(Db.IsPermissionDenied(e), $"expected permission denied, got {e.Number}: {e.Message}");
        }

        // The staff login sees every dealership's row, with or without a tenant pinned.
        foreach (var pinned in new Guid?[] { null, a })
        {
            await using var platform = await Db.OpenAsync(sql.PlatformConnectionString, pinned);
            var listed = (await Db.QueryAsync(platform, "EXEC chat.usp_ListSupportInbox")).Select(r => (Guid)r[0]!).ToHashSet();
            Assert.Contains(a, listed);
            Assert.Contains(b, listed);
        }

        // Granted inline to dp_platform only: not in the manifest, and dp_app holds nothing on it.
        Assert.Equal(0, await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'chat' AND ProcName = N'usp_ListSupportInbox'"));
        var grants = await Db.QueryAsync(sql.AdminConnectionString, """
            SELECT USER_NAME(grantee_principal_id) + N' ' + state_desc COLLATE DATABASE_DEFAULT + N' ' + permission_name COLLATE DATABASE_DEFAULT
            FROM sys.database_permissions WHERE major_id = OBJECT_ID(N'chat.usp_ListSupportInbox')
            """);
        Assert.Equal(["dp_platform GRANT EXECUTE"], grants.Select(r => (string)r[0]!));
    }

    /// <summary>The inbox rows of the given tenants, read as admin (the table is ProcOnly), ordered by tenant.</summary>
    private async Task<List<(Guid TenantId, DateTime LastMessageAt, DateTime? WaitingSince)>> InboxAsync(params Guid[] tenants)
    {
        var rows = await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT TenantId, LastMessageAt, WaitingSince FROM chat.SupportInbox WHERE TenantId IN (SELECT value FROM OPENJSON(@ids) WITH (value uniqueidentifier '$'))",
            ("@ids", System.Text.Json.JsonSerializer.Serialize(tenants)));
        return [.. rows.Select(r => ((Guid)r[0]!, DateTime.SpecifyKind((DateTime)r[1]!, DateTimeKind.Utc),
                r[2] is DateTime w ? DateTime.SpecifyKind(w, DateTimeKind.Utc) : (DateTime?)null))
            .OrderBy(r => r.Item1)];
    }

    [Fact]
    public async Task Existing_group_admin_and_general_manager_roles_gain_chat_support()
    {
        // A tenant onboarded before the migration: template roles copied without chat.support (simulated by provisioning, then removing
        // it), plus a custom role and a GeneralManager role whose permissions the tenant trimmed.
        var (tenantId, _) = await TestData.SeedTenantAsync(sql, "Backfill " + Unique());
        await using (var conn = await Db.OpenAsync(sql.AppConnectionString, tenantId))
        {
            await Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;");
            await Db.ExecAsync(conn, """
                DELETE rp FROM platform.RolePermission rp JOIN platform.Permission p ON p.Id = rp.PermissionId WHERE p.Code = N'chat.support';
                DELETE rp FROM platform.RolePermission rp JOIN platform.Role r ON r.Id = rp.RoleId JOIN platform.Permission p ON p.Id = rp.PermissionId
                WHERE r.TemplateCode = N'GeneralManager' AND p.Code = N'report.read';
                INSERT platform.Role (Id, TenantId, Name, TemplateCode, CreatedAt, UpdatedAt)
                VALUES (NEWID(), @t, N'Custom desk', NULL, SYSUTCDATETIME(), SYSUTCDATETIME());
                """, ("@t", tenantId));
        }

        Assert.Empty(await HoldersAsync(tenantId));

        // The migration's backfill, run as the migrator runs it (admin login, no tenant in SESSION_CONTEXT). Twice: idempotent. The
        // caller's XACT_ABORT setting survives the script, OFF as well as ON.
        foreach (var xactAbort in new[] { false, true })
            await using (var admin = await Db.OpenAsync(sql.AdminConnectionString))
            {
                await Db.ExecAsync(admin, xactAbort ? "SET XACT_ABORT ON;" : "SET XACT_ABORT OFF;");
                foreach (var batch in SqlScripts.GetBatches("010_chat_support_backfill"))
                    await Db.ExecAsync(admin, batch);
                Assert.Null(await Db.ScalarAsync(admin, "SELECT SESSION_CONTEXT(N'TenantId')"));
                Assert.Null(await Db.ScalarAsync(admin, "SELECT DATABASE_PRINCIPAL_ID(N'dp_migration_tenant_list')"));
                Assert.Equal(0, await Db.ScalarAsync(admin, "SELECT @@TRANCOUNT"));
                Assert.Equal(xactAbort, (int)(await Db.ScalarAsync(admin, "SELECT @@OPTIONS & 16384"))! != 0);
            }

        string[] receiving = ["GeneralManager", "GroupAdmin"];
        Assert.Equal(receiving, (await HoldersAsync(tenantId)).Order());

        // Down (local development) removes it from every tenant; Up restores it.
        await RunAsAdminAsync("010_chat_support_backfill_down");
        Assert.Empty(await HoldersAsync(tenantId));
        await RunAsAdminAsync("010_chat_support_backfill");
        Assert.Equal(receiving, (await HoldersAsync(tenantId)).Order());

        // Only chat.support was added: the permission the tenant removed stays removed.
        await using (var db = TenantScope.Create(sql, tenantId))
            Assert.False(await (
                from rp in db.Set<RolePermission>()
                join r in db.Set<Role>() on rp.RoleId equals r.Id
                join p in db.Set<Permission>() on rp.PermissionId equals p.Id
                where r.TemplateCode == "GeneralManager" && p.Code == "report.read"
                select rp).AnyAsync());

        // A tenant onboarded after the migration gets it straight from the templates.
        var (fresh, _) = await TestData.SeedTenantAsync(sql, "Fresh " + Unique());
        await using (var conn = await Db.OpenAsync(sql.AppConnectionString, fresh))
            await Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;");
        Assert.Equal(receiving, (await HoldersAsync(fresh)).Order());
    }

    private async Task RunAsAdminAsync(string script)
    {
        await using var admin = await Db.OpenAsync(sql.AdminConnectionString);
        foreach (var batch in SqlScripts.GetBatches(script))
            await Db.ExecAsync(admin, batch);
    }

    /// <summary>TemplateCode (or role name) of every role of the tenant that holds chat.support.</summary>
    private async Task<List<string>> HoldersAsync(Guid tenantId)
    {
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, tenantId);
        var rows = await Db.QueryAsync(conn, """
            SELECT COALESCE(r.TemplateCode, r.Name)
            FROM platform.RolePermission rp
            JOIN platform.Role r ON r.Id = rp.RoleId
            JOIN platform.Permission p ON p.Id = rp.PermissionId
            WHERE p.Code = N'chat.support'
            """);
        return [.. rows.Select(r => (string)r[0]!)];
    }

    [Fact]
    public async Task Rebuild_still_rejects_a_tenant_table_outside_known_schemas()
    {
        // Listing chat changed nothing for other schemas: a stray tenant table in dbo still fails the rebuild with 50011, and the chat
        // tables keep their predicates (the failed rebuild rolled back).
        try
        {
            await Db.ExecAsync(sql.AdminConnectionString,
                "CREATE TABLE dbo.ChatStrayTenantTable (Id int NOT NULL PRIMARY KEY, TenantId uniqueidentifier NOT NULL);");
            var e = await Assert.ThrowsAsync<SqlException>(() =>
                Db.ExecAsync(sql.AdminConnectionString, "EXEC security.usp_RebuildTenantPolicies;"));
            Assert.Equal(50011, e.Number);
            Assert.Contains("ChatStrayTenantTable", e.Message);
            Assert.DoesNotContain("[chat]", e.Message);
            foreach (var table in new[] { "chat.Thread", "chat.ThreadMember", "chat.Message" })
                Assert.Equal(4, await Db.ScalarAsync(sql.AdminConnectionString,
                    "SELECT COUNT(*) FROM sys.security_predicates WHERE target_object_id = OBJECT_ID(@t)", ("@t", table)));
        }
        finally
        {
            await Db.ExecAsync(sql.AdminConnectionString, "DROP TABLE IF EXISTS dbo.ChatStrayTenantTable;");
        }
    }

    /// <summary>
    /// Production upgrades run every migration before re-applying the repeatables (DatabaseMigrator), so when ChatThreads runs, the stored
    /// usp_RebuildTenantPolicies may be the one from before chat was listed. On a scratch database migrated to the migration before
    /// ChatThreads, the stored procedure is put back to that text (the HEAD script without chat) and a tenant is onboarded; applying
    /// ChatThreads must then succeed, cover the chat tables, and backfill chat.support into that tenant's roles.
    /// </summary>
    [Fact]
    public async Task ChatThreads_upgrades_a_database_whose_rebuild_procedure_predates_chat()
    {
        var name = "DealerPlatform_ChatUpgrade_" + Guid.NewGuid().ToString("N")[..8];
        var master = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var target = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = name }.ConnectionString;
        await Db.ExecAsync(master, $"CREATE DATABASE [{name}]");
        try
        {
            await using var db = new PlatformDbContext(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(target).Options, new NullTenantContext());
            var migrations = db.Database.GetMigrations().ToList();
            var chat = migrations.Single(m => m.EndsWith("_ChatThreads", StringComparison.Ordinal));
            var previous = migrations[migrations.IndexOf(chat) - 1];
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(previous);

            var rebuild = Assert.Single(SqlScripts.GetBatches("003_rebuild_tenant_policies"),
                b => b.Contains("PROCEDURE security.usp_RebuildTenantPolicies", StringComparison.Ordinal));
            var withoutChat = rebuild.Replace(", (N'chat')", "", StringComparison.Ordinal);
            Assert.NotEqual(rebuild, withoutChat);
            await Db.ExecAsync(target, withoutChat);
            Assert.DoesNotContain("N'chat'", (string)(await Db.ScalarAsync(target,
                "SELECT OBJECT_DEFINITION(OBJECT_ID(N'security.usp_RebuildTenantPolicies'))"))!);

            var tenant = Guid.NewGuid();
            await using (var admin = TenantScope.Create(sql, tenant, connectionString: target))
            {
                admin.Add(new Tenant { Id = tenant, Name = "Upgrade " + Unique(), Status = TenantStatus.Active });
                await admin.SaveChangesAsync();
            }

            await using (var conn = await Db.OpenAsync(target, tenant))
                await Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;");

            await migrator.MigrateAsync(chat);

            Assert.Contains("N'chat'", (string)(await Db.ScalarAsync(target,
                "SELECT OBJECT_DEFINITION(OBJECT_ID(N'security.usp_RebuildTenantPolicies'))"))!);
            foreach (var table in new[] { "chat.Thread", "chat.ThreadMember", "chat.Message" })
                Assert.Equal(4, await Db.ScalarAsync(target,
                    "SELECT COUNT(*) FROM sys.security_predicates WHERE target_object_id = OBJECT_ID(@t)", ("@t", table)));
            Assert.Equal(0, await Db.ScalarAsync(target,
                "SELECT COUNT(*) FROM sys.security_predicates WHERE target_object_id = OBJECT_ID(N'chat.SupportInbox')"));

            await using (var conn = await Db.OpenAsync(target, tenant))
            {
                var holders = (await Db.QueryAsync(conn, """
                        SELECT r.TemplateCode FROM platform.RolePermission rp
                        JOIN platform.Role r ON r.Id = rp.RoleId JOIN platform.Permission p ON p.Id = rp.PermissionId
                        WHERE p.Code = N'chat.support'
                        """))
                    .Select(r => (string)r[0]!).Order().ToArray();
                Assert.Equal(["GeneralManager", "GroupAdmin"], holders);
            }
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Db.ExecAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }
}

/// <summary>ChatThread.DirectKeyFor: the one place a direct thread's key is built.</summary>
public class ChatDirectKeyTests
{
    [Fact]
    public void Direct_key_is_order_independent_and_73_characters()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var key = ChatThread.DirectKeyFor(a, b);
        Assert.Equal(key, ChatThread.DirectKeyFor(b, a));
        Assert.Equal(ChatThread.DirectKeyLength, key.Length);
        Assert.Equal(73, key.Length);
        Assert.Equal(key, key.ToLowerInvariant());
        Assert.Equal(2, key.Split(':').Length);
    }

    [Fact]
    public void Direct_key_puts_the_ordinally_lower_string_first_not_the_sql_server_lower_id()
    {
        // SQL Server orders uniqueidentifier by its last six bytes first, so these two sort the other way round there.
        var a = new Guid("00000000-0000-0000-0000-ffffffffffff");
        var b = new Guid("ffffffff-0000-0000-0000-000000000000");
        Assert.True(new SqlGuid(a).CompareTo(new SqlGuid(b)) > 0);
        Assert.True(string.CompareOrdinal(a.ToString("D"), b.ToString("D")) < 0);

        Assert.Equal("00000000-0000-0000-0000-ffffffffffff:ffffffff-0000-0000-0000-000000000000", ChatThread.DirectKeyFor(a, b));
        Assert.Equal("00000000-0000-0000-0000-ffffffffffff:ffffffff-0000-0000-0000-000000000000", ChatThread.DirectKeyFor(b, a));
    }
}
