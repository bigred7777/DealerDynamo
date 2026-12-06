using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Tests.Infrastructure;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Api;

/// <summary>R13: a rooftop's TenantSetting row overrides the tenant's row (spec 6.1 "per tenant/rooftop").</summary>
[Collection("platform")]
public sealed class RooftopSettingsTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    [Fact]
    public async Task Rooftop_time_zone_row_overrides_tenant_row()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            db.Add(new TenantSetting { TenantId = tenantId, Key = RooftopClock.SettingKey, Value = "Eastern Standard Time" });
            db.Add(new TenantSetting { TenantId = tenantId, RooftopId = b, Key = RooftopClock.SettingKey, Value = "Pacific Standard Time" });
            await db.SaveChangesAsync();
        }

        var day = new DateOnly(2026, 3, 8);
        var summerNoonUtc = new DateTime(2026, 7, 1, 16, 0, 0, DateTimeKind.Utc);
        await using (var scope = Scope(tenantId, out var clock))
        {
            Assert.Equal((new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc)), clock.DayRange(a, day, day));
            Assert.Equal((new DateTime(2026, 3, 8, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 9, 7, 0, 0, DateTimeKind.Utc)), await clock.DayRangeAsync(b, day, day, default));
            Assert.Equal(new DateTime(2026, 7, 1, 12, 0, 0), clock.ToLocal(a, summerNoonUtc));
            Assert.Equal(new DateTime(2026, 7, 1, 9, 0, 0), clock.ToLocal(b, summerNoonUtc));
        }

        // Invalidating the tenant drops its rooftop overrides too.
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            var row = await db.Set<TenantSetting>().SingleAsync(s => s.RooftopId == b);
            row.Value = "Mountain Standard Time";
            await db.SaveChangesAsync();
        }

        await _api.Services.GetRequiredService<ITenantSettingsCache>().InvalidateAsync(tenantId, default);
        await using (var scope = Scope(tenantId, out var clock))
            Assert.Equal(new DateTime(2026, 7, 1, 10, 0, 0), clock.ToLocal(b, summerNoonUtc));
    }

    [Fact]
    public async Task Setting_keys_are_unique_per_tenant_and_per_rooftop()
    {
        var (tenantId, a, b) = await CrmTestData.TenantAsync(Sql);
        var (otherTenant, foreignRooftop, _) = await CrmTestData.TenantAsync(Sql);
        await using var conn = await Db.OpenAsync(Sql.AppConnectionString, tenantId);
        const string insert = "INSERT platform.TenantSetting (Id, TenantId, RooftopId, [Key], Value, CreatedAt, UpdatedAt) VALUES (NEWID(), @t, @r, N'K', N'v', SYSUTCDATETIME(), SYSUTCDATETIME())";

        await Db.ExecAsync(conn, insert, ("@t", tenantId), ("@r", DBNull.Value));
        await Db.ExecAsync(conn, insert, ("@t", tenantId), ("@r", a));
        await Db.ExecAsync(conn, insert, ("@t", tenantId), ("@r", b));
        foreach (var rooftop in new object[] { DBNull.Value, a })
        {
            var duplicate = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, insert, ("@t", tenantId), ("@r", rooftop)));
            Assert.True(duplicate.Number is 2601 or 2627, duplicate.Message);
        }

        // The composite FK (TenantId, RooftopId) refuses another tenant's rooftop.
        var foreign = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, insert, ("@t", tenantId), ("@r", foreignRooftop)));
        Assert.Equal(547, foreign.Number);
        _ = otherTenant;
    }

    private AsyncServiceScope Scope(Guid tenantId, out RooftopClock clock)
    {
        var scope = _api.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<RequestTenantContext>().SetTenant(tenantId, Guid.NewGuid());
        clock = scope.ServiceProvider.GetRequiredService<RooftopClock>();
        return scope;
    }
}
