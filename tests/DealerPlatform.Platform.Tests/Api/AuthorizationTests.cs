using System.Net;
using System.Text.Json;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Auth;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Service;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using Role = DealerPlatform.Data.Platform.Role;

namespace DealerPlatform.Platform.Tests.Api;

[Collection("platform")]
public sealed class AuthorizationTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private const string TenantAccessDenied = "https://dealer-platform/errors/tenant-access-denied";

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync()
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(Sql, "Authz " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    private Task<SignedInUser> SignInAsync(Guid tenantId) => TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);

    /// <summary>A role holding <paramref name="permissions"/>, assigned to the user at each rooftop. Returns the role id.</summary>
    private async Task<Guid> GrantAsync(Guid tenantId, Guid userId, string roleName, string[] permissions, params Guid[] rooftops)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = roleName };
        db.Add(role);
        foreach (var permissionId in await db.Set<Permission>().Where(p => permissions.Contains(p.Code)).Select(p => p.Id).ToListAsync())
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
        return role.Id;
    }

    /// <summary>A PlatformDbContext resolved from the API's services, bound to the tenant, so the API's interceptors run.</summary>
    private AsyncServiceScope ApiScope(Guid tenantId, Guid userId, out PlatformDbContext db)
    {
        var scope = _api.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<RequestTenantContext>().SetTenant(tenantId, userId);
        db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        return scope;
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(status == response.StatusCode, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(body).RootElement.Clone();
        Assert.Equal(type, root.GetProperty("type").GetString());
        return root;
    }

    [Fact]
    public async Task Salesperson_at_A_is_403_on_rooftop_B()
    {
        var (t, a, b) = await TenantAsync();
        var user = await SignInAsync(t);
        await GrantAsync(t, user.UserId, "Desk A", ["deal.desk"], a);

        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);
        await ProblemAsync(await user.Client.GetAsync($"/test/rooftops/{b}/deals"), HttpStatusCode.Forbidden, Forbidden);
        // A rooftop that does not exist (or belongs to another tenant) is indistinguishable from one the user cannot use.
        await ProblemAsync(await user.Client.GetAsync($"/test/rooftops/{Guid.NewGuid()}/deals"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Group_admin_allowed_on_both_rooftops()
    {
        var (t, a, b) = await TenantAsync();
        var user = await SignInAsync(t);
        await GrantAsync(t, user.UserId, "Group admin", ["deal.desk", "customer.read"], a, b);

        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{b}/deals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync("/test/customers")).StatusCode);
    }

    [Fact]
    public async Task Missing_permission_is_403()
    {
        var (t, a, _) = await TenantAsync();
        var reader = await SignInAsync(t);
        await GrantAsync(t, reader.UserId, "Reader", ["customer.read"], a);
        var nobody = await SignInAsync(t);

        Assert.Equal(HttpStatusCode.OK, (await reader.Client.GetAsync("/test/customers")).StatusCode);
        await ProblemAsync(await reader.Client.GetAsync($"/test/rooftops/{a}/deals"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await nobody.Client.GetAsync("/test/customers"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Anonymous_and_operator_never_reach_permission_endpoints()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.NewClient().GetAsync("/test/customers")).StatusCode);

        var email = TestSignIn.NewEmail();
        await using (var scope = _api.Services.CreateAsyncScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().CreateAsync(new IdentityAccount
            {
                UserName = email, Email = email, EmailConfirmed = true, IsPlatformOperator = true, CreatedAt = DateTime.UtcNow,
            }, TestSignIn.Password);
            Assert.True(created.Succeeded);
        }
        var client = _api.NewClient();
        await TestSignIn.LoginAsync(client, email, TestSignIn.Password);
        // Restricted (not yet enrolled) operator: the MFA gate refuses first.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/test/customers")).StatusCode);
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()));
        // Enrolled operator: no tenant, so a 403 problem, not a 500.
        await ProblemAsync(await client.GetAsync("/test/customers"), HttpStatusCode.Forbidden, TenantAccessDenied);
    }

    [Fact]
    public async Task Role_change_takes_effect_on_next_request()
    {
        var (t, a, _) = await TenantAsync();
        var user = await SignInAsync(t);
        await GrantAsync(t, user.UserId, "Desk", ["deal.desk"], a);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);

        // The permissions are cached in Redis, with a TTL of at most 60 seconds (R11).
        var redis = _api.Services.GetRequiredService<IConnectionMultiplexer>();
        var key = _api.Services.GetRequiredService<RedisKeys>().Tenant(t, $"perm:{user.UserId:N}");
        var ttl = await redis.GetDatabase().KeyTimeToLiveAsync(key);
        Assert.NotNull(ttl);
        Assert.InRange(ttl.Value, TimeSpan.Zero, TimeSpan.FromSeconds(60));

        // Remove the assignment through the API's own DbContext (so its interceptor runs): the next request is refused, no TTL wait.
        var scope = ApiScope(t, user.UserId, out var db);
        await using (scope)
        {
            var assignment = await db.Set<UserRooftopRole>().SingleAsync(x => x.UserId == user.UserId);
            db.Remove(assignment);
            await db.SaveChangesAsync();
        }
        await ProblemAsync(await user.Client.GetAsync($"/test/rooftops/{a}/deals"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Role_permission_change_invalidates_every_user_holding_the_role()
    {
        var (t, a, b) = await TenantAsync();
        var first = await SignInAsync(t);
        var second = await SignInAsync(t);
        var roleId = await GrantAsync(t, first.UserId, "Shared desk", ["deal.desk"], a);
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new UserRooftopRole { TenantId = t, UserId = second.UserId, RooftopId = b, RoleId = roleId });
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.OK, (await first.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await second.Client.GetAsync($"/test/rooftops/{b}/deals")).StatusCode);

        var scope = ApiScope(t, first.UserId, out var api);
        await using (scope)
        {
            api.RemoveRange(await api.Set<RolePermission>().Where(x => x.RoleId == roleId).ToListAsync());
            await api.SaveChangesAsync();
        }
        await ProblemAsync(await first.Client.GetAsync($"/test/rooftops/{a}/deals"), HttpStatusCode.Forbidden, Forbidden);
        await ProblemAsync(await second.Client.GetAsync($"/test/rooftops/{b}/deals"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Failed_save_does_not_invalidate_and_cache_survives()
    {
        var (t, a, _) = await TenantAsync();
        var user = await SignInAsync(t);
        await GrantAsync(t, user.UserId, "Desk", ["deal.desk"], a);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);
        var redis = _api.Services.GetRequiredService<IConnectionMultiplexer>();
        var key = _api.Services.GetRequiredService<RedisKeys>().Tenant(t, $"perm:{user.UserId:N}");

        var scope = ApiScope(t, user.UserId, out var db);
        await using (scope)
        {
            // A duplicate assignment violates the unique index: the save fails, so nothing changed and nothing is evicted.
            var existing = await db.Set<UserRooftopRole>().AsNoTracking().SingleAsync(x => x.UserId == user.UserId);
            db.Add(new UserRooftopRole { TenantId = t, UserId = user.UserId, RooftopId = existing.RooftopId, RoleId = existing.RoleId });
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        }
        Assert.True(await redis.GetDatabase().KeyExistsAsync(key));
    }

    [Fact]
    public async Task WhereAllowedRooftop_filters_rows()
    {
        var (t, a, b) = await TenantAsync();
        var user = await SignInAsync(t);
        var roleId = await GrantAsync(t, user.UserId, "Reader A", ["customer.read"], a);
        await using (var db = TenantScope.Create(Sql, t))
        {
            db.Add(new PayType { TenantId = t, RooftopId = a, Code = "CP", Name = "Customer pay", Category = PayTypeCategory.Customer });
            db.Add(new PayType { TenantId = t, RooftopId = b, Code = "WR", Name = "Warranty", Category = PayTypeCategory.Warranty });
            await db.SaveChangesAsync();
        }

        var response = await user.Client.GetAsync("/test/pay-types");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["CP"], JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().Select(e => e.GetString()!).ToArray());

        // Assigning the role at B through the API's context evicts the cached permissions.
        var scope = ApiScope(t, user.UserId, out var api);
        await using (scope)
        {
            api.Add(new UserRooftopRole { TenantId = t, UserId = user.UserId, RooftopId = b, RoleId = roleId });
            await api.SaveChangesAsync();
        }
        response = await user.Client.GetAsync("/test/pay-types");
        Assert.Equal(["CP", "WR"], JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.EnumerateArray().Select(e => e.GetString()!).ToArray());
    }

    [Fact]
    public async Task Cancellation_after_commit_neither_throws_nor_skips_eviction()
    {
        var (t, a, _) = await TenantAsync();
        var user = await SignInAsync(t);
        var roleId = await GrantAsync(t, user.UserId, "Desk", ["deal.desk"], a);
        Assert.Equal(HttpStatusCode.OK, (await user.Client.GetAsync($"/test/rooftops/{a}/deals")).StatusCode);

        using var cts = new CancellationTokenSource();
        _api.CommitHook.OnCommitted = cts.Cancel; // the request is aborted just after the commit
        var scope = ApiScope(t, user.UserId, out var db);
        await using (scope)
        {
            // A RolePermission change: the interceptor must read the role's holders after the commit, with the token already cancelled.
            db.RemoveRange(await db.Set<RolePermission>().Where(x => x.RoleId == roleId).ToListAsync());
            await db.SaveChangesAsync(cts.Token); // must not throw: the data is committed
        }
        Assert.True(cts.IsCancellationRequested);
        _api.CommitHook.OnCommitted = null;
        await ProblemAsync(await user.Client.GetAsync($"/test/rooftops/{a}/deals"), HttpStatusCode.Forbidden, Forbidden);
    }

    [Fact]
    public async Task Redis_timeout_falls_back_to_sql()
    {
        // StackExchange.Redis: RedisTimeoutException is a TimeoutException, not a RedisException.
        Assert.False(typeof(RedisException).IsAssignableFrom(typeof(RedisTimeoutException)));
        Assert.True(typeof(TimeoutException).IsAssignableFrom(typeof(RedisTimeoutException)));

        var (t, a, _) = await TenantAsync();
        var user = await SignInAsync(t);
        await GrantAsync(t, user.UserId, "Desk", ["deal.desk"], a);
        var cache = new PermissionCache(
            TimingOutRedis.Create(), _api.Services.GetRequiredService<RedisKeys>(),
            _api.Services.GetRequiredService<Func<Guid, PlatformDbContext>>(),
            _api.Services.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PermissionCache>>());

        var permissions = await cache.GetAsync(t, user.UserId, default);
        Assert.True(permissions.Has("deal.desk", a));
    }
}

/// <summary>An IConnectionMultiplexer whose database throws <see cref="RedisTimeoutException"/> from every call.</summary>
internal class TimingOutRedis : System.Reflection.DispatchProxy
{
    public static IConnectionMultiplexer Create()
    {
        var multiplexer = Create<IConnectionMultiplexer, TimingOutRedis>();
        ((TimingOutRedis)(object)multiplexer).Database = Create<IDatabase, TimingOutRedis>();
        return multiplexer;
    }

    private IDatabase? Database { get; set; }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args) =>
        targetMethod?.Name == nameof(IConnectionMultiplexer.GetDatabase)
            ? Database
            : throw new RedisTimeoutException("simulated timeout", CommandStatus.Unknown);
}
