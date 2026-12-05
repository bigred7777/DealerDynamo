using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Platform.Tests.Data;

[Collection("platform")]
public class GrantHardeningTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private async Task<SqlException> ApplyGrantsThrowsAsync() =>
        await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;"));

    [Fact]
    public async Task ApplyGrants_throws_if_dp_app_added_to_db_datareader()
    {
        await Db.ExecAsync(Sql.AdminConnectionString, "ALTER ROLE db_datareader ADD MEMBER dp_app;");
        try
        {
            var ex = await ApplyGrantsThrowsAsync();
            Assert.Contains("dp_app", ex.Message);
            Assert.Contains("db_datareader", ex.Message);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "ALTER ROLE db_datareader DROP MEMBER dp_app;");
        }

        await Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;");
    }

    [Fact]
    public async Task ApplyGrants_throws_if_dp_relay_owns_a_schema()
    {
        var schema = "s" + Unique();
        await Db.ExecAsync(Sql.AdminConnectionString, $"CREATE SCHEMA [{schema}] AUTHORIZATION dp_relay;");
        try
        {
            var ex = await ApplyGrantsThrowsAsync();
            Assert.Contains(schema, ex.Message);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, $"DROP SCHEMA [{schema}];");
        }
    }

    [Fact]
    public async Task ApplyGrants_throws_on_public_grant()
    {
        await Db.ExecAsync(Sql.AdminConnectionString, "GRANT SELECT ON OBJECT::platform.Tenant TO public;");
        try
        {
            var ex = await ApplyGrantsThrowsAsync();
            Assert.Contains("public", ex.Message);
            Assert.Contains("[platform].[Tenant]", ex.Message);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "REVOKE SELECT ON OBJECT::platform.Tenant FROM public;");
        }
    }

    [Fact]
    public async Task ApplyGrants_succeeds_on_the_intended_topology()
    {
        await Db.ExecAsync(Sql.AdminConnectionString, "EXEC security.usp_ApplyGrants;");
    }

    private async Task<Guid> SeedOutboxAsync(Guid tenant)
    {
        await using var db = TenantScope.Create(Sql, tenant);
        var m = new OutboxMessage
        {
            TenantId = tenant, Type = "t", RoutingKey = "platform.test.happened", CorrelationId = Guid.NewGuid(),
            PayloadJson = "{}", OccurredAt = DateTime.UtcNow,
        };
        db.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    [Fact]
    public async Task Relay_can_update_only_dispatch_columns()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Relay " + Unique());
        var id = await SeedOutboxAsync(t);

        await using var conn = await Db.OpenAsync(Sql.RelayConnectionString);
        var denied = await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE platform.OutboxMessage SET PayloadJson = N'{\"x\":1}' WHERE Id = @i", ("@i", id)));
        Assert.Equal(230, denied.Number);

        var rows = await Db.ExecAsync(conn,
            "UPDATE platform.OutboxMessage SET DispatchedAt = SYSUTCDATETIME(), Attempts = Attempts + 1 WHERE Id = @i", ("@i", id));
        Assert.Equal(1, rows);
    }

    [Fact]
    public async Task Relay_cannot_read_inbox()
    {
        await using var conn = await Db.OpenAsync(Sql.RelayConnectionString);
        var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM platform.InboxMessage"));
        Assert.Equal(229, ex.Number);
    }

    [Fact]
    public async Task Provisioning_clash_raises_50044()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Clash " + Unique());
        var name = (string)(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT TOP 1 Name FROM platform.RoleTemplate ORDER BY Code"))!;
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
        {
            await Db.ExecAsync(admin,
                "INSERT platform.Role (Id, TenantId, Name, TemplateCode, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @n, NULL, SYSUTCDATETIME(), SYSUTCDATETIME())",
                ("@t", t), ("@n", name));
        }

        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, t);
        var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "EXEC platform.usp_ProvisionTenantRoles;"));
        Assert.Equal(50044, ex.Number);
        Assert.Contains("role name already used by a custom role: " + name, ex.Message);
    }

    [Fact]
    public async Task Non_subject_user_update_leaves_route_untouched()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Route " + Unique());
        var userId = Guid.NewGuid();
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new User { Id = userId, TenantId = t, Email = Unique() + "@example.test", DisplayName = "Before", Status = UserStatus.Active });
            await db.SaveChangesAsync();
        }

        var subject = "sub-" + Unique();
        await Routing.LinkIdentityAsync(Sql, t, userId, subject);

        // A probe column survives only if the route row is never deleted and re-inserted.
        await Db.ExecAsync(Sql.AdminConnectionString, "ALTER TABLE platform.IdentityRoute ADD Probe int NULL;");
        try
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.IdentityRoute SET Probe = 1 WHERE IdentityProviderSubject = @s", ("@s", subject));

            await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, t))
                await Db.ExecAsync(admin, "UPDATE platform.[User] SET DisplayName = N'After' WHERE Id = @u", ("@u", userId));

            Assert.Equal(1, await Db.ScalarAsync(Sql.AdminConnectionString,
                "SELECT Probe FROM platform.IdentityRoute WHERE IdentityProviderSubject = @s", ("@s", subject)));
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "ALTER TABLE platform.IdentityRoute DROP COLUMN Probe;");
        }
    }
}
