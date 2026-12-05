using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Web;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Data;

[Collection("platform")]
public class EfHardeningTests(PlatformFixture platform)
{
    private SqlServerFixture Sql => platform.Sql;

    private PlatformDbContext As(Guid tenant) => TenantScope.Create(Sql, tenant);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private async Task<(Guid Tenant, Guid Rooftop, Guid Customer)> CustomerAsync()
    {
        var (t, r) = await TestData.SeedTenantAsync(Sql, "Hardening " + Unique());
        await using var db = As(t);
        var c = new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = "Ada", LastName = "Lovelace" };
        db.Add(c);
        await db.SaveChangesAsync();
        return (t, r, c.Id);
    }

    private async Task<(Guid Tenant, Guid Domain)> VerifiedDomainAsync()
    {
        var (t, r) = await TestData.SeedTenantAsync(Sql, "Hardening " + Unique());
        Guid themeId;
        await using (var admin = TenantScope.Create(Sql, null, connectionString: Sql.AdminConnectionString))
        {
            var theme = new Theme { Code = "t-" + Unique(), Name = "Theme", LayoutJson = "{}", IsActive = true };
            admin.Add(theme);
            await admin.SaveChangesAsync();
            themeId = theme.Id;
        }

        await using var db = As(t);
        var site = new Site { TenantId = t, RooftopId = r, Name = "Main", Status = SiteStatus.Draft, ThemeId = themeId, DefaultLocale = "en-US" };
        db.Add(site);
        await db.SaveChangesAsync();
        var domain = new SiteDomain { TenantId = t, SiteId = site.Id, Hostname = $"{Unique()}.example.test" };
        db.Add(domain);
        await db.SaveChangesAsync();
        await Routing.VerifySiteDomainAsync(Sql, t, domain.Id);
        return (t, domain.Id);
    }

    private async Task<object?> RawAsync(Guid tenant, string sql, params (string, object)[] args)
    {
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenant);
        return await Db.ScalarAsync(conn, sql, args);
    }

    [Fact]
    public async Task Remove_on_soft_deletable_sets_IsDeleted()
    {
        var (t, _, c) = await CustomerAsync();
        await using (var db = As(t))
        {
            db.Remove(await db.Set<Customer>().SingleAsync(x => x.Id == c));
            await db.SaveChangesAsync();
        }

        Assert.Equal(true, await RawAsync(t, "SELECT IsDeleted FROM crm.Customer WHERE Id = @i", ("@i", c)));
        await using var read = As(t);
        Assert.False(await read.Set<Customer>().AnyAsync(x => x.Id == c));
    }

    [Fact]
    public async Task Remove_on_non_soft_deletable_deletes()
    {
        var (t, _) = await TestData.SeedTenantAsync(Sql, "Hardening " + Unique());
        // platform.User is neither soft-deletable nor protected from delete for dp_app.
        var userId = Guid.NewGuid();
        await using (var db = As(t))
        {
            db.Add(new DealerPlatform.Data.Platform.User { Id = userId, TenantId = t, Email = $"{Unique()}@example.test", DisplayName = "U" });
            await db.SaveChangesAsync();
        }

        await using (var db = As(t))
        {
            db.Remove(await db.Set<DealerPlatform.Data.Platform.User>().SingleAsync(x => x.Id == userId));
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await RawAsync(t, "SELECT COUNT(*) FROM platform.[User] WHERE Id = @i", ("@i", userId)));
    }

    [Fact]
    public async Task HardDelete_purges_soft_deletable()
    {
        var (t, _, c) = await CustomerAsync();
        await using (var db = As(t))
        {
            db.HardDelete(await db.Set<Customer>().SingleAsync(x => x.Id == c));
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await RawAsync(t, "SELECT COUNT(*) FROM crm.Customer WHERE Id = @i", ("@i", c)));
    }

    [Fact]
    public async Task Detached_update_of_site_domain_succeeds_when_denied_columns_unchanged()
    {
        var (t, id) = await VerifiedDomainAsync();
        SiteDomain detached;
        await using (var read = As(t))
            detached = await read.Set<SiteDomain>().AsNoTracking().SingleAsync(x => x.Id == id);

        detached.IsPrimary = true;
        await using (var db = As(t))
        {
            db.Update(detached);
            await db.SaveChangesAsync();
        }

        Assert.Equal(true, await RawAsync(t, "SELECT IsPrimary FROM web.SiteDomain WHERE Id = @i", ("@i", id)));
        Assert.NotNull(await RawAsync(t, "SELECT VerifiedAt FROM web.SiteDomain WHERE Id = @i", ("@i", id)));
    }

    [Fact]
    public async Task Changing_VerifiedAt_through_ef_throws_DeniedColumnWriteException()
    {
        var (t, id) = await VerifiedDomainAsync();
        await using var db = As(t);
        var d = await db.Set<SiteDomain>().SingleAsync(x => x.Id == id);
        d.VerifiedAt = DateTime.UtcNow.AddDays(1);
        var e = await Assert.ThrowsAsync<DeniedColumnWriteException>(() => db.SaveChangesAsync());
        Assert.Equal("web.SiteDomain", e.Table);
        Assert.Equal("VerifiedAt", e.Column);
    }

    [Fact]
    public async Task DateTimes_read_back_as_utc()
    {
        var (t, id) = await VerifiedDomainAsync();
        await using var db = As(t);
        var d = await db.Set<SiteDomain>().SingleAsync(x => x.Id == id);
        Assert.Equal(DateTimeKind.Utc, d.CreatedAt.Kind);
        Assert.Equal(DateTimeKind.Utc, d.VerifiedAt!.Value.Kind);
    }

    [Fact]
    public async Task Local_kind_datetime_write_throws()
    {
        var (t, _, c) = await CustomerAsync();
        await using var db = As(t);
        db.Add(new Activity
        {
            TenantId = t, CustomerId = c, Kind = ActivityKind.Note, Body = "x",
            OccurredAt = DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Local)
        });
        await Assert.ThrowsAnyAsync<Exception>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Pooled_context_registration_throws()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ITenantContext>(new Pooled());
        services.AddDbContextPool<PlatformDbContext>(o => o.UseSqlServer(Sql.AppConnectionString));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var e = Assert.Throws<InvalidOperationException>(() => db.Model);
        Assert.Equal("PlatformDbContext must not be pooled", e.Message);
    }

    [Fact]
    public async Task App_cannot_delete_message_activity_or_raw_payload()
    {
        foreach (var table in new[] { "crm.Message", "crm.Activity", "crm.LeadRawPayload" })
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(Sql.AppConnectionString, $"DELETE {table} WHERE 1 = 0"));
            Assert.Equal(229, e.Number);
        }
    }

    [Fact]
    public async Task Denied_column_map_matches_security_ColumnDeny()
    {
        var rows = await Db.QueryAsync(Sql.AdminConnectionString, "SELECT SchemaName, TableName, ColumnName, Permission FROM security.ColumnDeny");
        Assert.All(rows, r => Assert.Equal("UPDATE", (string)r[3]!));
        var db = rows.Select(r => $"{r[0]}.{r[1]}.{r[2]}").Order().ToList();
        var map = DeniedColumnInterceptor.DeniedColumns
            .SelectMany(kv => kv.Value.Select(c => $"{kv.Key}.{c}")).Order().ToList();
        Assert.Equal(db, map);
    }

    private sealed class Pooled : ITenantContext
    {
        public Guid? TenantId => null;
        public Guid? UserId => null;
    }
}
