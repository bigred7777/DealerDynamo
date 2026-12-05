using DealerPlatform.Api.Authorization;
using DealerPlatform.Data;
using DealerPlatform.Data.Service;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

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
        // GET and HEAD (MapGet alone does not match HEAD).
        endpoints.MapMethods("/test/ping", [HttpMethods.Get, HttpMethods.Head], () => Results.Ok()).RequirePermission("customer.read");
        // GET endpoints that write anyway: impersonation is read-only even when an endpoint forgets that a GET must not write.
        endpoints.MapGet("/test/impersonated-write", async (PlatformDbContext db, CancellationToken ct) =>
        {
            var rooftop = await db.Set<DealerPlatform.Data.Platform.Rooftop>().Select(r => r.Id).FirstAsync(ct);
            db.Add(new PayType { TenantId = db.Tenant.TenantId!.Value, RooftopId = rooftop, Code = "W" + Guid.NewGuid().ToString("N")[..6], Name = "Written", Category = PayTypeCategory.Customer });
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        }).RequirePermission("customer.read");
        endpoints.MapGet("/test/impersonated-bulk-write", async (PlatformDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Set<PayType>().ExecuteUpdateAsync(s => s.SetProperty(p => p.Name, "Changed"), ct)))
            .RequirePermission("customer.read");
    };
}

/// <summary>
/// A middleware ahead of the whole pipeline (before authentication and tenant resolution) that tries to resolve the request's
/// <see cref="PlatformDbContext"/> on <c>/test/early-db</c>: answers "refused" when the host's ordering guard throws.
/// </summary>
internal sealed class EarlyDbContextStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, nextMiddleware) =>
        {
            if (!context.Request.Path.Equals("/test/early-db", StringComparison.Ordinal))
            {
                await nextMiddleware(context);
                return;
            }
            string outcome;
            try
            {
                context.RequestServices.GetRequiredService<PlatformDbContext>();
                outcome = "resolved";
            }
            catch (InvalidOperationException)
            {
                outcome = "refused";
            }
            await context.Response.WriteAsync(outcome);
        });
        next(app);
    };
}
