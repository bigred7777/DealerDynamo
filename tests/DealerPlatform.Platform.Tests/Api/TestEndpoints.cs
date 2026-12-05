using DealerPlatform.Api.Authorization;
using DealerPlatform.Data;
using DealerPlatform.Data.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Test-only endpoints, mapped by the test factory (never by the production Program) onto the host's own endpoint builder, so the
/// real pipeline (authentication, tenant resolution, fallback policy, MFA gate) runs in front of them.
/// </summary>
internal sealed class TestEndpointsStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        next(app);
        var endpoints = app.Properties["__EndpointRouteBuilder"] as IEndpointRouteBuilder
            ?? throw new InvalidOperationException("The host has no global endpoint route builder.");

        endpoints.MapGet("/test/rooftops/{rooftopId:guid}/deals", () => Results.Ok(new { ok = true })).RequirePermission("deal.desk");
        endpoints.MapGet("/test/customers", () => Results.Ok(new { ok = true })).RequirePermission("customer.read");
        endpoints.MapGet("/test/pay-types", async (PlatformDbContext db, IRooftopScope scope, CancellationToken ct) =>
            Results.Ok(await db.Set<PayType>().AsNoTracking()
                .WhereAllowedRooftop(scope, "customer.read").OrderBy(p => p.Code).Select(p => p.Code).ToListAsync(ct)))
            .RequirePermission("customer.read");
        // The database user the request's PlatformDbContext runs as (dp_app_test for tenant users, dp_platform_test when impersonating).
        endpoints.MapGet("/test/db-user", async (PlatformDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Database.SqlQueryRaw<string>("SELECT USER_NAME() AS Value").SingleAsync(ct)))
            .RequirePermission("customer.read");
    };
}
