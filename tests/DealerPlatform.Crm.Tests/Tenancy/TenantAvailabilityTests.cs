using DealerPlatform.Caching;
using DealerPlatform.Crm;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Crm.Tests.Tenancy;

/// <summary>
/// Plan 5 Task 2: <see cref="TenantAvailability.StatusAsync"/> reads the tenant's status uncached (send, lead and inbound gates decide
/// on it), <see cref="ITenantAvailability.IsOnlineAsync"/> reads it through the settings cache (website serving).
/// </summary>
[Collection("platform")]
public sealed class TenantAvailabilityTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Avail " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private async Task SetStatusAsync(Guid tenantId, TenantStatus status)
    {
        await using var conn = await Db.OpenAsync(Sql.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC platform.usp_SetTenantStatus @Status = @s, @Reason = N'Availability test'", ("@s", status.ToString()));
    }

    [Fact]
    public async Task Availability_reads_uncached_status()
    {
        var t = await TenantAsync();
        var cache = _api.Services.GetRequiredService<ITenantSettingsCache>();
        Assert.Equal(TenantStatus.Active, (await cache.GetAsync(t, default)).Status); // cached now

        await SetStatusAsync(t, TenantStatus.Suspended);
        Assert.Equal(TenantStatus.Active, (await cache.GetAsync(t, default)).Status); // the cache has not seen it

        await using (var db = TenantScope.Create(Sql, t))
            Assert.Equal(TenantStatus.Suspended, await TenantAvailability.StatusAsync(db, default));

        // Inside the caller's transaction: the read joins it (no second connection, no error for an enlisted command).
        await SetStatusAsync(t, TenantStatus.Active);
        await using (var db = TenantScope.Create(Sql, t))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(TenantStatus.Active, await TenantAvailability.StatusAsync(db, default));
            await tx.CommitAsync();
        }
    }

    [Fact]
    public async Task Is_online_false_for_suspended_and_closed()
    {
        Assert.True(TenantAvailability.IsActive(TenantStatus.Trial));
        Assert.True(TenantAvailability.IsActive(TenantStatus.Active));
        Assert.False(TenantAvailability.IsActive(TenantStatus.Suspended));
        Assert.False(TenantAvailability.IsActive(TenantStatus.Closed));

        var t = await TenantAsync();
        var availability = _api.Services.GetRequiredService<ITenantAvailability>();
        var cache = _api.Services.GetRequiredService<ITenantSettingsCache>();
        Assert.True(await availability.IsOnlineAsync(t, default));

        foreach (var (status, online) in new[] { (TenantStatus.Trial, true), (TenantStatus.Suspended, false), (TenantStatus.Closed, false) })
        {
            await SetStatusAsync(t, status);
            await cache.InvalidateAsync(t, default);
            Assert.Equal(online, await availability.IsOnlineAsync(t, default));
        }
    }

    [Fact]
    public async Task Is_online_false_for_an_unknown_tenant()
    {
        // Final review C5: a tenant that does not exist is never online (no exception reaches the caller).
        var availability = _api.Services.GetRequiredService<ITenantAvailability>();
        Assert.False(await availability.IsOnlineAsync(Guid.NewGuid(), default));
    }

    [Fact]
    public void Registered_in_the_workers_host_too()
    {
        // Final review C5: both hosts register it (each has the settings cache it needs).
        var services = new ServiceCollection();
        services.AddCrmWorkers(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.Contains(services, d => d.ServiceType == typeof(ITenantAvailability) && d.ImplementationType == typeof(TenantAvailabilityService));
    }
}
