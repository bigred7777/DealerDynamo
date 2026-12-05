using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

[Collection("sql")]
public class RlsBehaviorTests(SqlServerFixture sql)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private async Task<((Guid T, Guid R) A, (Guid T, Guid R) B)> SeedTwoAsync()
        => (await TestData.SeedTenantAsync(sql, "A " + Unique()), await TestData.SeedTenantAsync(sql, "B " + Unique()));

    private static async Task<SqlException> AssertBlockedAsync(Func<Task> act)
    {
        var e = await Assert.ThrowsAnyAsync<Exception>(act);
        var sqlEx = e as SqlException ?? e.InnerException as SqlException;
        Assert.True(sqlEx is not null, $"Expected a SqlException, got {e}");
        Assert.True(Db.IsBlockPredicate(sqlEx), $"Expected block predicate error 33504, got {sqlEx.Number}: {sqlEx.Message}");
        return sqlEx;
    }

    private static async Task AssertDeniedAsync(Func<Task> act)
    {
        var e = await Assert.ThrowsAsync<SqlException>(act);
        Assert.True(Db.IsPermissionDenied(e), $"Expected permission denied, got {e.Number}: {e.Message}");
    }

    private async Task<Guid> AddOutboxAsync(Guid tenant)
    {
        await using var db = TenantScope.Create(sql, tenant);
        var m = new OutboxMessage
        {
            TenantId = tenant, Type = "t", RoutingKey = "k", CorrelationId = Guid.NewGuid(),
            PayloadJson = "{}", OccurredAt = DateTime.UtcNow,
        };
        db.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    [Fact]
    public async Task Tenant_reads_only_own_rooftops()
    {
        var (a, b) = await SeedTwoAsync();
        await using var db = TenantScope.Create(sql, a.T);
        var rooftops = await db.Set<Rooftop>().AsNoTracking().ToListAsync();
        Assert.Contains(rooftops, r => r.Id == a.R);
        Assert.All(rooftops, r => Assert.Equal(a.T, r.TenantId));
        Assert.Null(await db.Set<Rooftop>().FirstOrDefaultAsync(r => r.Id == b.R));
    }

    [Fact]
    public async Task Insert_with_other_tenant_id_is_blocked()
    {
        var (a, b) = await SeedTwoAsync();
        await using var db = TenantScope.Create(sql, a.T);
        db.Add(new Rooftop { TenantId = b.T, Name = "Sneaky", DealerCode = "S-" + Unique() });
        await AssertBlockedAsync(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Update_moving_row_to_other_tenant_is_blocked()
    {
        var (a, b) = await SeedTwoAsync();
        // EF refuses to modify TenantId (part of the alternate key), so issue the statement directly.
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, a.T);
        await AssertBlockedAsync(() => Db.ExecAsync(conn,
            "UPDATE platform.Rooftop SET TenantId = @b WHERE Id = @r", ("@b", b.T), ("@r", a.R)));
        Assert.Equal(a.T, await Db.ScalarAsync(conn, "SELECT TenantId FROM platform.Rooftop WHERE Id = @r", ("@r", a.R)));
    }

    [Fact]
    public async Task Delete_of_other_tenant_row_affects_zero_rows()
    {
        var (a, b) = await SeedTwoAsync();
        var team = new Team { TenantId = b.T, Name = "B team" };
        await using (var dbB = TenantScope.Create(sql, b.T))
        {
            dbB.Add(team);
            await dbB.SaveChangesAsync();
        }

        await using (var connA = await Db.OpenAsync(sql.AppConnectionString, a.T))
        {
            Assert.Equal(0, await Db.ExecAsync(connA, "DELETE FROM platform.Team WHERE Id = @id", ("@id", team.Id)));
            Assert.Equal(0, await Db.ExecAsync(connA, "UPDATE platform.Team SET Name = N'hijacked' WHERE Id = @id", ("@id", team.Id)));
        }

        await using var check = TenantScope.Create(sql, b.T);
        var stored = await check.Set<Team>().AsNoTracking().SingleAsync(t => t.Id == team.Id);
        Assert.Equal("B team", stored.Name);
    }

    [Fact]
    public async Task No_tenant_context_sees_nothing_and_cannot_insert()
    {
        var (a, _) = await SeedTwoAsync();
        await AddOutboxAsync(a.T);

        await using (var db = TenantScope.Create(sql, null))
        {
            Assert.Equal(0, await db.Set<Rooftop>().CountAsync());
            Assert.Equal(0, await db.Set<OutboxMessage>().CountAsync());
            db.Add(new Rooftop { TenantId = a.T, Name = "Orphan", DealerCode = "O-" + Unique() });
            await AssertBlockedAsync(() => db.SaveChangesAsync());
        }

        // Every covered table, read with no tenant set, returns zero rows -- for the app login and even for the admin (dbo).
        var tables = (await Db.QueryAsync(sql.AdminConnectionString, """
                SELECT DISTINCT QUOTENAME(s.name) + '.' + QUOTENAME(t.name)
                FROM sys.security_predicates p
                JOIN sys.tables t ON t.object_id = p.target_object_id
                JOIN sys.schemas s ON s.schema_id = t.schema_id
                WHERE p.predicate_type = 0;
                """))
            .Select(r => (string)r[0]!).ToList();
        Assert.Contains("[platform].[Rooftop]", tables);

        await using var admin = await Db.OpenAsync(sql.AdminConnectionString);
        await using var app = await Db.OpenAsync(sql.AppConnectionString);
        foreach (var table in tables)
        {
            Assert.True(0 == (int)(await Db.ScalarAsync(admin, $"SELECT COUNT(*) FROM {table}"))!, $"admin sees rows in {table} with no tenant");
            var canRead = (int)(await Db.ScalarAsync(app, $"SELECT HAS_PERMS_BY_NAME(N'{table}', 'OBJECT', 'SELECT')"))! == 1;
            if (canRead)
                Assert.True(0 == (int)(await Db.ScalarAsync(app, $"SELECT COUNT(*) FROM {table}"))!, $"app sees rows in {table} with no tenant");
        }
    }

    [Fact]
    public async Task Tenant_cannot_read_or_write_other_tenants_outbox()
    {
        var (a, b) = await SeedTwoAsync();
        var bMessage = await AddOutboxAsync(b.T);
        var aMessage = await AddOutboxAsync(a.T);

        await using var db = TenantScope.Create(sql, a.T);
        Assert.False(await db.Set<OutboxMessage>().AnyAsync(m => m.Id == bMessage));
        Assert.False(await db.Set<OutboxMessage>().AnyAsync(m => m.TenantId == b.T));
        Assert.True(await db.Set<OutboxMessage>().AnyAsync(m => m.Id == aMessage));

        db.Add(new OutboxMessage
        {
            TenantId = b.T, Type = "t", RoutingKey = "k", CorrelationId = Guid.NewGuid(), PayloadJson = "{}", OccurredAt = DateTime.UtcNow,
        });
        await AssertBlockedAsync(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Relay_reads_all_tenants_outbox()
    {
        var (a, b) = await SeedTwoAsync();
        var ma = await AddOutboxAsync(a.T);
        var mb = await AddOutboxAsync(b.T);

        await using var relay = await Db.OpenAsync(sql.RelayConnectionString);
        Assert.Equal(2, (int)(await Db.ScalarAsync(relay,
            "SELECT COUNT(*) FROM platform.OutboxMessage WHERE Id IN (@a, @b) AND DispatchedAt IS NULL", ("@a", ma), ("@b", mb)))!);
        Assert.Equal(2, await Db.ExecAsync(relay,
            "UPDATE platform.OutboxMessage SET DispatchedAt = SYSUTCDATETIME(), Attempts = Attempts + 1 WHERE Id IN (@a, @b)",
            ("@a", ma), ("@b", mb)));
        Assert.Equal(2, (int)(await Db.ScalarAsync(relay,
            "SELECT COUNT(*) FROM platform.OutboxMessage WHERE Id IN (@a, @b) AND DispatchedAt IS NOT NULL", ("@a", ma), ("@b", mb)))!);

        // The relay only reads and marks; it never creates, deletes or re-homes messages.
        await AssertDeniedAsync(() => Db.ExecAsync(relay, "UPDATE platform.OutboxMessage SET TenantId = @b WHERE Id = @a", ("@a", ma), ("@b", b.T)));
        await AssertDeniedAsync(() => Db.ExecAsync(relay, "DELETE FROM platform.OutboxMessage WHERE Id = @a", ("@a", ma)));
        await AssertDeniedAsync(() => Db.ExecAsync(relay, """
            INSERT platform.OutboxMessage (Id, TenantId, Type, RoutingKey, CorrelationId, PayloadJson, OccurredAt, Attempts, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, N't', N'k', NEWID(), N'{}', SYSUTCDATETIME(), 0, SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@t", a.T)));
    }

    [Fact]
    public async Task Relay_has_no_access_to_inbox_and_each_tenant_sees_only_its_own()
    {
        var (a, b) = await SeedTwoAsync();
        var ids = new List<Guid>();
        foreach (var t in new[] { a.T, b.T })
        {
            await using var db = TenantScope.Create(sql, t);
            var m = new InboxMessage { TenantId = t, MessageId = Guid.NewGuid(), Consumer = "c", ProcessedAt = DateTime.UtcNow };
            db.Add(m);
            await db.SaveChangesAsync();
            ids.Add(m.Id);
        }

        // Consumers write the inbox as dp_app; the relay's inbox grants were revoked (RelayColumnGrants).
        await using var relay = await Db.OpenAsync(sql.RelayConnectionString);
        await AssertDeniedAsync(() => Db.ScalarAsync(relay, "SELECT COUNT(*) FROM platform.InboxMessage"));
        await AssertDeniedAsync(() => Db.ExecAsync(relay, "UPDATE platform.InboxMessage SET ProcessedAt = SYSUTCDATETIME()"));

        await using var connA = await Db.OpenAsync(sql.AppConnectionString, a.T);
        Assert.Equal(0, (int)(await Db.ScalarAsync(connA,
            "SELECT COUNT(*) FROM platform.InboxMessage WHERE Id = @b", ("@b", ids[1])))!);
    }

    [Fact]
    public async Task Relay_role_cannot_read_customer_tables()
    {
        await using var relay = await Db.OpenAsync(sql.RelayConnectionString);
        foreach (var table in new[] { "platform.Rooftop", "platform.Tenant", "platform.[User]", "platform.AuditLog", "platform.IdentityRoute" })
            await AssertDeniedAsync(() => Db.ScalarAsync(relay, $"SELECT COUNT(*) FROM {table}"));
    }

    [Fact]
    public async Task Platform_role_lists_tenants_but_tenant_session_sees_only_itself()
    {
        var (a, b) = await SeedTwoAsync();
        await using (var platform = await Db.OpenAsync(sql.PlatformConnectionString))
        {
            Assert.Equal(2, (int)(await Db.ScalarAsync(platform,
                "SELECT COUNT(*) FROM platform.Tenant WHERE Id IN (@a, @b)", ("@a", a.T), ("@b", b.T)))!);
            // Only the tenant list is opened up: tenant data still needs a tenant context.
            Assert.Equal(0, (int)(await Db.ScalarAsync(platform, "SELECT COUNT(*) FROM platform.Rooftop"))!);
            await AssertDeniedAsync(() => Db.ExecAsync(platform,
                "UPDATE platform.Tenant SET Name = Name WHERE Id = @a", ("@a", a.T)));
        }

        await using (var impersonating = await Db.OpenAsync(sql.PlatformConnectionString, a.T))
        {
            Assert.Equal(1, (int)(await Db.ScalarAsync(impersonating,
                "SELECT COUNT(*) FROM platform.Rooftop WHERE Id IN (@a, @b)", ("@a", a.R), ("@b", b.R)))!);
        }

        await using var db = TenantScope.Create(sql, a.T);
        var visible = await db.Set<Tenant>().AsNoTracking().Select(t => t.Id).ToListAsync();
        Assert.Equal([a.T], visible);
    }
}
