using DealerPlatform.Data.Common;

namespace DealerPlatform.Api.Authorization;

/// <summary>
/// The rooftops at which the signed-in user holds a permission. <see cref="AllowedRooftops"/> throws unless the request's permissions
/// are loaded: <c>RequirePermission</c> loads them; otherwise call <see cref="RooftopScope.LoadAsync"/> first.
/// </summary>
public interface IRooftopScope
{
    IReadOnlySet<Guid> AllowedRooftops(string permission);
}

/// <summary>
/// Scoped. Reads the permissions <see cref="PermissionService"/> memoised for this request; the <c>RequirePermission</c> filter loads
/// them, and an endpoint without it must call <see cref="LoadAsync"/> first. Asking before they are loaded throws rather than
/// returning an empty (or a wrong) set.
/// </summary>
public sealed class RooftopScope(PermissionService permissions, Auth.RequestTenantContext request) : IRooftopScope
{
    public async Task LoadAsync(CancellationToken ct)
    {
        if (request.IsImpersonating)
            await permissions.GetForImpersonationAsync(ct);
        else if (request.UserId is { } userId)
            await permissions.GetAsync(userId, ct);
    }

    public IReadOnlySet<Guid> AllowedRooftops(string permission) =>
        permissions.Loaded?.RooftopsWith(permission)
        ?? (request.UserId is null
            ? new HashSet<Guid>()
            : throw new InvalidOperationException("Permissions are not loaded for this request: use RequirePermission or call RooftopScope.LoadAsync first."));
}

public static class RooftopScopeExtensions
{
    /// <summary>Keeps the rows of rooftops where the user holds <paramref name="permission"/> (an empty scope yields no rows).</summary>
    public static IQueryable<T> WhereAllowedRooftop<T>(this IQueryable<T> query, IRooftopScope scope, string permission) where T : RooftopEntity
    {
        var allowed = scope.AllowedRooftops(permission).ToList();
        return query.Where(row => allowed.Contains(row.RooftopId));
    }
}
