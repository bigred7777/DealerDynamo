using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

[Collection("sql")]
public class SessionContextTests(SqlServerFixture sql)
{
    private const string ReadTenant = "SELECT CAST(SESSION_CONTEXT(N'TenantId') AS uniqueidentifier)";
    private const string ReadUser = "SELECT CAST(SESSION_CONTEXT(N'UserId') AS uniqueidentifier)";

    private static async Task<object?> ScalarAsync(PlatformDbContext db, string text, Action<System.Data.Common.DbCommand>? setup = null)
    {
        await db.Database.OpenConnectionAsync();
        await using var cmd = db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = text;
        setup?.Invoke(cmd);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    [Fact]
    public async Task Context_sets_tenant_session_value()
    {
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        await using var db = TenantScope.Create(sql, tenant, user);

        Assert.Equal(tenant, await ScalarAsync(db, ReadTenant));
        Assert.Equal(user, await ScalarAsync(db, ReadUser));
    }

    [Fact]
    public async Task Tenant_value_is_read_only()
    {
        await using var db = TenantScope.Create(sql, Guid.NewGuid());

        await Assert.ThrowsAsync<SqlException>(() => ScalarAsync(db,
            "EXEC sp_set_session_context N'TenantId', @other",
            cmd =>
            {
                var p = cmd.CreateParameter();
                p.ParameterName = "@other";
                p.Value = Guid.NewGuid();
                cmd.Parameters.Add(p);
            }));
    }

    [Fact]
    public async Task Pooled_connection_serves_second_tenant_correctly()
    {
        var pooled = new SqlConnectionStringBuilder(sql.AppConnectionString)
        {
            MaxPoolSize = 1,
            Pooling = true,
            ApplicationName = nameof(Pooled_connection_serves_second_tenant_correctly),
        }.ConnectionString;
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        int spidA, spidB, spidNone;
        await using (var scopeA = TenantScope.Create(sql, a, connectionString: pooled))
        {
            Assert.Equal(a, await ScalarAsync(scopeA, ReadTenant));
            spidA = Convert.ToInt32(await ScalarAsync(scopeA, "SELECT @@SPID"));
        }

        await using (var scopeB = TenantScope.Create(sql, b, connectionString: pooled))
        {
            Assert.Equal(b, await ScalarAsync(scopeB, ReadTenant));
            spidB = Convert.ToInt32(await ScalarAsync(scopeB, "SELECT @@SPID"));
        }

        await using (var scopeNone = TenantScope.Create(sql, null, connectionString: pooled))
        {
            Assert.Null(await ScalarAsync(scopeNone, ReadTenant));
            Assert.Null(await ScalarAsync(scopeNone, ReadUser));
            spidNone = Convert.ToInt32(await ScalarAsync(scopeNone, "SELECT @@SPID"));
        }

        Assert.Equal(spidA, spidB);
        Assert.Equal(spidA, spidNone);
    }

    [Fact]
    public async Task No_tenant_means_null_session_value()
    {
        await using var db = TenantScope.Create(sql, null);

        Assert.Null(await ScalarAsync(db, ReadTenant));
    }

    /// <summary>Plan 4 Task 1: a sibling carries the tenant and user on its own connection, outside the original's transaction.</summary>
    [Fact]
    public async Task Sibling_sets_the_same_session_values_on_its_own_connection()
    {
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        await using var db = TenantScope.Create(sql, tenant, user);
        await using var tx = await db.Database.BeginTransactionAsync();
        await using var sibling = db.CreateSibling();
        Assert.Equal(tenant, await ScalarAsync(sibling, ReadTenant));
        Assert.Equal(user, await ScalarAsync(sibling, ReadUser));
        Assert.Null(sibling.Database.CurrentTransaction);
        Assert.NotSame(db.Database.GetDbConnection(), sibling.Database.GetDbConnection());
    }

    /// <summary>Fix round 1 (M6): a context built on an explicit connection has no sibling (it would share that connection).</summary>
    [Fact]
    public async Task Sibling_of_an_explicit_connection_context_is_refused()
    {
        await using var connection = new SqlConnection(sql.AppConnectionString);
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connection).Options;
        await using var db = new PlatformDbContext(options, new DealerPlatform.Data.Tenancy.NullTenantContext());
        Assert.Throws<InvalidOperationException>(() => db.CreateSibling());
    }
}
