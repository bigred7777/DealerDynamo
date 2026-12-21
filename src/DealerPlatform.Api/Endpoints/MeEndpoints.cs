using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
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
/// <para>
/// CRM daily work Task 2 (design 6.2): per rooftop, the permission codes the user holds there (read uncached, as the roles are) and the
/// rooftop's time zone as an IANA id, so screens show only the controls a person may use and show times in store time.
/// </para>
/// </summary>
public static partial class MeEndpoints
{
    public sealed record MeResponse(
        Guid TenantId, string TenantName, Guid UserId, string Email, string DisplayName, IReadOnlyList<MeRooftop> Rooftops, bool IsTenantAdmin);

    /// <summary>The permission <c>/api/admin</c> requires at every rooftop.</summary>
    public const string TenantAdminPermission = "tenant.admin";

    /// <summary>
    /// One rooftop of the user: its roles there, the permission codes those roles grant (distinct, ordinal order; empty when they grant
    /// nothing) and its time zone as an IANA id ("America/New_York"), from its own <c>TimeZone</c> setting or else the dealership's; empty
    /// when neither is set or the value is not a Windows time zone id the server can convert.
    /// </summary>
    public sealed record MeRooftop(Guid RooftopId, string Name, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions, string TimeZone);

    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/me", GetAsync).RequireTenant().WithTags("Me").WithName("getMe").Produces<MeResponse>();
        return app;
    }

    private static async Task<IResult> GetAsync(
        RequestTenantContext request, PlatformDbContext db, PeopleDirectory people, ITenantSettingsCache settings, ILoggerFactory loggers,
        CancellationToken ct)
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

        // Read here, uncached, like the rest of the response (the permission cache is left to the permission filters: filling it from /api/me
        // would pin a just-signed-in user's permissions for its lifetime). The same join as PermissionCache, so the screens see the rows the
        // permission filters enforce; the filters read those rows through a cache of up to 60 seconds, so for up to a minute after a role
        // change a control shown here can still be refused, and the screen shows the standard answer for that (design 7).
        var grants = await (
                from assignment in db.Set<UserRooftopRole>().AsNoTracking()
                join grant in db.Set<RolePermission>() on assignment.RoleId equals grant.RoleId
                join permission in db.Set<Permission>() on grant.PermissionId equals permission.Id
                where assignment.UserId == userId
                select new { assignment.RooftopId, permission.Code })
            .Distinct()
            .ToListAsync(ct);
        var codes = grants.ToLookup(g => g.RooftopId, g => g.Code);
        // The snapshot the tenant middleware already read for this request (cached); a store's own TimeZone row first, then the dealership's.
        var snapshot = await settings.GetAsync(tenantId, ct);

        var rooftops = assignments
            .GroupBy(a => (a.Id, a.Name))
            .OrderBy(g => g.Key.Name, StringComparer.Ordinal)
            .Select(g => new MeRooftop(g.Key.Id, g.Key.Name,
                [.. g.Select(a => a.Role).Distinct().Order(StringComparer.Ordinal)],
                [.. codes[g.Key.Id].Distinct().Order(StringComparer.Ordinal)],
                IanaZone(snapshot.Setting(SettingKeys.TimeZone, g.Key.Id))))
            .ToList();
        // The "every rooftop" rule is the admin filter's own.
        var adminRooftops = grants.Where(g => g.Code == TenantAdminPermission).Select(g => g.RooftopId).Distinct().ToList();
        IReadOnlySet<string> adminCode = new HashSet<string>(StringComparer.Ordinal) { TenantAdminPermission };
        var isTenantAdmin = await PermissionRequirementExtensions.HoldsEverywhereAsync(
            db, new UserPermissions(adminRooftops.ToDictionary(id => id, _ => adminCode)), TenantAdminPermission, ct);
        return TypedResults.Ok(new MeResponse(tenantId, tenantName, userId, user.Email, user.DisplayName, rooftops, isTenantAdmin));
    }

    /// <summary>
    /// The IANA id of a Windows time zone id (the <c>TimeZone</c> setting holds Windows ids; browsers format with IANA ids), or empty for a
    /// missing, blank or unknown value: <c>/api/me</c> never fails for it. The server's clock (<c>RooftopClock</c>) resolves the same setting
    /// with <c>TimeZoneInfo.FindSystemTimeZoneById</c>: the two agree for every value the settings accept (Windows ids),
    /// not for a value written past the settings check (an IANA id, which this answers empty and the clock resolves).
    /// </summary>
    internal static string IanaZone(string? windowsId) =>
        !string.IsNullOrWhiteSpace(windowsId) && TimeZoneInfo.TryConvertWindowsIdToIanaId(windowsId, out var iana) ? iana : "";

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The name of user {UserId} in tenant {TenantId} could not be read ({ErrorType}); /api/me answered with the placeholder")]
    private static partial void LogKeyUnavailable(ILogger logger, Guid userId, Guid tenantId, string errorType);
}
