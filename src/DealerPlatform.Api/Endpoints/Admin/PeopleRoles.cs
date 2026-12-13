using DealerPlatform.Data;
using DealerPlatform.Data.Platform;

namespace DealerPlatform.Api.Endpoints.Admin;

/// <summary>
/// User management Task 2: the rules the People page shares with its writes (Task 3). Which roles an administrator assigns per store, what each
/// one means in the dealer's words, and who counts as an administrator.
/// </summary>
internal static class PeopleRoles
{
    /// <summary>The template whose role is the "Administrator" switch (U2): never offered in the per-store role list.</summary>
    public const string GroupAdminTemplate = "GroupAdmin";

    /// <summary>The permission that makes an administrator (<c>/api/admin</c> requires it at every store).</summary>
    public const string AdministratorPermission = AdminEndpoints.Permission;

    /// <summary>
    /// One plain sentence per assignable role, keyed by template code (spec section 6: one table in code). Roles without a template (none in
    /// production: there is no role editor) have no description and are not offered.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> Descriptions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["Salesperson"] = "Works with customers and leads, books appointments and writes deals.",
        ["BdcAgent"] = "Follows up leads and customers and books appointments.",
        ["SalesManager"] = "Runs sales: assigns leads, desks and books deals, prices vehicles and sees reports.",
        ["FiManager"] = "Books deals, pulls credit and sells finance and protection products.",
        ["ServiceAdvisor"] = "Opens and closes repair orders and books service appointments.",
        ["Technician"] = "Sees repair orders and records their work on them.",
        ["PartsCounter"] = "Sells parts and keeps parts stock up to date.",
        ["Office"] = "Keeps the books: posts entries, closes periods and sees reports.",
        ["GeneralManager"] = "Can do everything at the store except dealership administration.",
    };

    /// <summary>The assignable template codes, in template order (<see cref="Data.Seed.ReferenceData.RoleTemplates"/>), Group Admin left out.</summary>
    public static readonly IReadOnlyList<string> Assignable =
        [.. Data.Seed.ReferenceData.RoleTemplates.Select(t => t.Code).Where(c => c != GroupAdminTemplate)];

    /// <summary>
    /// The ids of the dealership's people who are administrators: they hold <see cref="AdministratorPermission"/> at EVERY store of the
    /// dealership (and it has at least one store). The same rule as the <c>/api/admin</c> gate and <c>/api/me</c> <c>isTenantAdmin</c>
    /// (<see cref="Authorization.PermissionRequirementExtensions.HoldsEverywhereAsync"/>), for every person in one query; whatever their state
    /// (callers that count Active administrators add that filter). While roles come only from the templates (no role editor), only Group Admin
    /// grants that permission, so this equals "holds Group Admin at every store", which is what the Administrator switch assigns.
    /// Composable: run on <paramref name="db"/>, bound to <paramref name="tenantId"/> (RLS), with the tenant also named.
    /// </summary>
    public static IQueryable<Guid> AdministratorIds(PlatformDbContext db, Guid tenantId)
    {
        ArgumentNullException.ThrowIfNull(db);
        var stores = db.Set<Rooftop>().Where(r => r.TenantId == tenantId);
        var grants =
            from assignment in db.Set<UserRooftopRole>()
            join grant in db.Set<RolePermission>() on assignment.RoleId equals grant.RoleId
            join permission in db.Set<Permission>() on grant.PermissionId equals permission.Id
            where assignment.TenantId == tenantId && permission.Code == AdministratorPermission
            select new { assignment.UserId, assignment.RooftopId };
        return
            from user in db.Set<User>()
            where user.TenantId == tenantId
                  && stores.Any()
                  && stores.All(store => grants.Any(g => g.UserId == user.Id && g.RooftopId == store.Id))
            select user.Id;
    }
}
