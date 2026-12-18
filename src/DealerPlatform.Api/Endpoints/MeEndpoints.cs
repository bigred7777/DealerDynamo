using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints;

/// <summary>
/// <c>GET /api/me</c>: the signed-in tenant user, read as their tenant (RLS), with their rooftops and roles there, and (Plan 5 Task 10)
/// <c>isTenantAdmin</c>: whether they hold <c>tenant.admin</c> at every rooftop of the tenant, which is what <c>/api/admin</c> requires.
/// An impersonating operator is refused here as before (no user). Chat plan Task 8: <c>tenantName</c>, the name of the user's own
/// dealership (read as that tenant, so never another's), for the dealership areas' side menu. Staff never get an answer here.
/// <para>
/// People data encryption, Task 4: the name and address come from <see cref="PeopleDirectory"/> (decrypted; the encrypted columns are the
/// only ones since Task 7); an unreadable self is <see cref="PeopleDirectory.UnavailableName"/> with an empty address. Unlike every other reader,
/// a key-encryption key that cannot be reached does not answer 503 here (every page of the dealer application loads this): the answer is
/// 200 with that placeholder, and one Warning is logged with the ids and the exception type only.
/// </para>
/// </summary>
public static partial class MeEndpoints
{
    public sealed record MeResponse(
        Guid TenantId, string TenantName, Guid UserId, string Email, string DisplayName, IReadOnlyList<MeRooftop> Rooftops, bool IsTenantAdmin);

    /// <summary>The permission <c>/api/admin</c> requires at every rooftop.</summary>
    public const string TenantAdminPermission = "tenant.admin";

    public sealed record MeRooftop(Guid RooftopId, string Name, IReadOnlyList<string> Roles);

    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/me", GetAsync).RequireTenant().WithTags("Me").WithName("getMe").Produces<MeResponse>();
        return app;
    }

    private static async Task<IResult> GetAsync(
        RequestTenantContext request, PlatformDbContext db, PeopleDirectory people, ILoggerFactory loggers, CancellationToken ct)
    {
        var userId = request.UserId!.Value;
        var tenantId = request.TenantId!.Value;
        Person user;
        try
        {
            user = await people.PersonOfAsync(db, userId, ct) ?? throw new InvalidOperationException("The signed-in user was not found in their dealership.");
        }
        catch (KeyEncryptionUnavailableException e)
        {
            LogKeyUnavailable(loggers.CreateLogger(typeof(MeEndpoints).FullName!), userId, tenantId, e.GetType().Name);
            user = new Person(userId, PeopleDirectory.UnavailableName, "", false);
        }
        var tenantName = await db.Set<Tenant>().AsNoTracking().Where(t => t.Id == tenantId).Select(t => t.Name).SingleAsync(ct);
        var assignments = await (
                from assignment in db.Set<UserRooftopRole>().AsNoTracking()
                join rooftop in db.Set<Rooftop>() on assignment.RooftopId equals rooftop.Id
                join role in db.Set<Role>() on assignment.RoleId equals role.Id
                where assignment.UserId == userId
                select new { rooftop.Id, rooftop.Name, Role = role.Name })
            .ToListAsync(ct);

        var rooftops = assignments
            .GroupBy(a => (a.Id, a.Name))
            .OrderBy(g => g.Key.Name, StringComparer.Ordinal)
            .Select(g => new MeRooftop(g.Key.Id, g.Key.Name, [.. g.Select(a => a.Role).Distinct().Order(StringComparer.Ordinal)]))
            .ToList();
        // Read here, uncached, like the rest of the response (the permission cache is left to the permission filters: filling it from /api/me
        // would pin a just-signed-in user's permissions for its lifetime); the "every rooftop" rule is the admin filter's own.
        var adminRooftops = await (
                from assignment in db.Set<UserRooftopRole>().AsNoTracking()
                join grant in db.Set<RolePermission>() on assignment.RoleId equals grant.RoleId
                join permission in db.Set<Permission>() on grant.PermissionId equals permission.Id
                where assignment.UserId == userId && permission.Code == TenantAdminPermission
                select assignment.RooftopId)
            .Distinct()
            .ToListAsync(ct);
        IReadOnlySet<string> adminCode = new HashSet<string>(StringComparer.Ordinal) { TenantAdminPermission };
        var isTenantAdmin = await PermissionRequirementExtensions.HoldsEverywhereAsync(
            db, new UserPermissions(adminRooftops.ToDictionary(id => id, _ => adminCode)), TenantAdminPermission, ct);
        return TypedResults.Ok(new MeResponse(tenantId, tenantName, userId, user.Email, user.DisplayName, rooftops, isTenantAdmin));
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The name of user {UserId} in tenant {TenantId} could not be read ({ErrorType}); /api/me answered with the placeholder")]
    private static partial void LogKeyUnavailable(ILogger logger, Guid userId, Guid tenantId, string errorType);
}
