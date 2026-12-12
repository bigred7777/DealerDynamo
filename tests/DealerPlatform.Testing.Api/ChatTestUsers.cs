using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Testing.Api;

/// <summary>A dealership for chat tests: its id, its one rooftop and its signed-in users, in the order asked for.</summary>
public sealed record ChatDealership(Guid TenantId, Guid RooftopId, IReadOnlyList<SignedInUser> Users)
{
    public SignedInUser this[int index] => Users[index];
}

/// <summary>A chat dealership whose users' cookies are reachable (chat plan Task 5: for hub connections).</summary>
public sealed record RealtimeChatDealership(Guid TenantId, Guid RooftopId, IReadOnlyList<CookieUser> Users)
{
    public CookieUser this[int index] => Users[index];
}

/// <summary>
/// Chat plan Task 2: dealerships with signed-in users for the chat endpoint tests. Each user has a distinct display name
/// (<see cref="DisplayName"/>); the users named in <c>withSupport</c> get a role holding <c>chat.support</c> at the rooftop, the others
/// have no role at all (colleague chat needs no permission). About a second per user: create only the users a test needs.
/// </summary>
public static class ChatTestUsers
{
    public const string SupportPermission = "chat.support";

    private static readonly string[] Names = ["Avery Example", "Blake Example", "Casey Example", "Devon Example"];

    /// <summary>The display name given to the user at <paramref name="index"/>.</summary>
    public static string DisplayName(int index) => Names[index];

    public static async Task<ChatDealership> CreateDealershipAsync(ApiFactory api, SqlServerFixture sql, int users, params int[] withSupport)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(withSupport);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(users, Names.Length);
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(sql, "Chat " + Guid.NewGuid().ToString("N")[..10]);
        var signedIn = await Task.WhenAll(Enumerable.Range(0, users)
            .Select(i => TestSignIn.CreateAsync(sql, api.NewClient, tenantId, api.Time, displayName: Names[i])));
        await GrantSupportAsync(sql, tenantId, rooftopId, [.. withSupport.Select(i => signedIn[i].UserId)]);
        return new ChatDealership(tenantId, rooftopId, signedIn);
    }

    /// <summary>
    /// <see cref="CreateDealershipAsync"/> with each user's cookies in a container the test holds (<see cref="RealtimeClients.SignInAsync"/>), so
    /// the users can open hub connections.
    /// </summary>
    public static async Task<RealtimeChatDealership> CreateRealtimeDealershipAsync(ApiFactory api, SqlServerFixture sql, int users, params int[] withSupport)
    {
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(withSupport);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(users, Names.Length);
        var (tenantId, rooftopId) = await TestData.SeedTenantAsync(sql, "Chat " + Guid.NewGuid().ToString("N")[..10]);
        var signedIn = await Task.WhenAll(Enumerable.Range(0, users).Select(async i =>
        {
            var cookies = new System.Net.CookieContainer();
            var user = await TestSignIn.CreateAsync(sql, () => RealtimeClients.NewClient(api, cookies), tenantId, api.Time, displayName: Names[i]);
            return new CookieUser(user, cookies);
        }));
        await GrantSupportAsync(sql, tenantId, rooftopId, [.. withSupport.Select(i => signedIn[i].UserId)]);
        return new RealtimeChatDealership(tenantId, rooftopId, signedIn);
    }

    /// <summary>Gives the users a new role holding <c>chat.support</c> at the rooftop (nothing when there are none).</summary>
    private static async Task GrantSupportAsync(SqlServerFixture sql, Guid tenantId, Guid rooftopId, IReadOnlyList<Guid> userIds)
    {
        if (userIds.Count > 0)
        {
            await using var db = TenantScope.Create(sql, tenantId);
            var role = new Role { TenantId = tenantId, Name = "Chat support " + Guid.NewGuid().ToString("N")[..6] };
            db.Add(role);
            var permissionId = await db.Set<Permission>().Where(p => p.Code == SupportPermission).Select(p => p.Id).SingleAsync();
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
            foreach (var userId in userIds)
                db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftopId, RoleId = role.Id });
            await db.SaveChangesAsync();
        }
    }

    /// <summary>Sets a user's status (as the app login, in its tenant), for example to Disabled.</summary>
    public static async Task SetStatusAsync(SqlServerFixture sql, Guid tenantId, Guid userId, UserStatus status)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var user = await db.Set<User>().SingleAsync(u => u.Id == userId);
        user.Status = status;
        await db.SaveChangesAsync();
    }
}
