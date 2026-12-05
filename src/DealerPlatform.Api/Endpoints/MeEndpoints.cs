using DealerPlatform.Api.Auth;
using DealerPlatform.Data;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints;

/// <summary><c>GET /api/me</c>: the signed-in tenant user, read as their tenant (RLS), with their rooftops and roles there.</summary>
public static class MeEndpoints
{
    public sealed record MeResponse(Guid TenantId, Guid UserId, string Email, string DisplayName, IReadOnlyList<MeRooftop> Rooftops);

    public sealed record MeRooftop(Guid RooftopId, string Name, IReadOnlyList<string> Roles);

    public static IEndpointRouteBuilder MapMeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/me", GetAsync).RequireTenant();
        return app;
    }

    private static async Task<IResult> GetAsync(RequestTenantContext request, PlatformDbContext db, CancellationToken ct)
    {
        var userId = request.UserId!.Value;
        var user = await db.Set<User>().AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.Email, u.DisplayName }).SingleAsync(ct);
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
        return TypedResults.Ok(new MeResponse(request.TenantId!.Value, userId, user.Email, user.DisplayName, rooftops));
    }
}
