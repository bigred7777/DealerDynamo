using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Reporting;

/// <summary>
/// Read-only context for dashboards and reports (Plan 3 Task 17). Same model and the same per-instance interceptors as
/// <see cref="PlatformDbContext"/> (above all <see cref="TenantSessionInterceptor"/>: every connection it opens sets the scope's
/// tenant in SESSION_CONTEXT, so RLS filters exactly as for the request's own context). The API host registers it on
/// <c>ConnectionStrings:Reporting</c> when that is set (the same dp_app login, <c>ApplicationIntent=ReadOnly</c> so an availability
/// group can route it to a readable secondary), otherwise on <c>ConnectionStrings:App</c>.
/// <para>
/// Read-only: queries are not tracked (<see cref="QueryTrackingBehavior.NoTracking"/>), every SaveChanges throws, and
/// <see cref="ReadOnlyCommandInterceptor"/> refuses any command that is not a read (<c>ExecuteUpdate</c>, <c>ExecuteDelete</c>, raw
/// SQL). Like
/// <see cref="PlatformDbContext"/>, never pooled.
/// </para>
/// </summary>
public sealed class ReportingDbContext(DbContextOptions<ReportingDbContext> options, ITenantContext tenant)
    : PlatformDbContext(options, tenant)
{
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).AddInterceptors(ReadOnlyCommandInterceptor.Instance);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess) => throw ReadOnly();

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default) => throw ReadOnly();

    private static InvalidOperationException ReadOnly() => new("ReportingDbContext is read-only.");
}
