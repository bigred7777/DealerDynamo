using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity.Schema;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace DealerPlatform.Api.Hosting;

/// <summary>Registers the data, caching and encryption services the API uses.</summary>
public static class PlatformServices
{
    public static IServiceCollection AddPlatformServices(this IServiceCollection services, IConfiguration configuration)
    {
        var connections = ApiConnectionStrings.From(configuration);
        services.AddSingleton(connections);
        services.TryAddSingleton(TimeProvider.System);

        // The request's tenant, user, correlation id and IP: one object, seen through the three interfaces the data layer reads.
        services.AddScoped<RequestTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<RequestTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<RequestTenantContext>());
        services.AddScoped<IRequestInfo>(sp => sp.GetRequiredService<RequestTenantContext>());

        // Never pooled: the tenant interceptor is per instance (global constraint).
        // The permission interceptor evicts cached permissions after a role change is saved (it resolves its cache lazily: the cache reads through the context factory below).
        // Ordering contract: the login is chosen when the context is first resolved: dp_app for tenant users, dp_platform for an
        // operator impersonating a tenant (its SESSION_CONTEXT is that tenant, with no user). That choice is only right after
        // TenantResolutionMiddleware has decided, so inside an HTTP request the context may be resolved only after it ran (in
        // endpoints, or middleware after UsePlatformAuth); resolving it earlier throws instead of silently picking dp_app.
        // While impersonating, ImpersonationWriteGuard makes the context refuse every write (read-only support access), except on an
        // endpoint marked ImpersonatedWriteMetadata under a live impersonation session (Plan 5 Task 6).
        services.AddHttpContextAccessor();
        services.AddSingleton<PermissionInvalidationInterceptor>();
        services.AddDbContext<PlatformDbContext>((sp, o) =>
        {
            var request = sp.GetRequiredService<RequestTenantContext>();
            if (!request.TenantResolved && sp.GetRequiredService<IHttpContextAccessor>().HttpContext is not null)
                throw new InvalidOperationException(
                    "The request's PlatformDbContext was resolved before tenant resolution ran, so its login cannot be chosen yet. "
                    + "Resolve it in an endpoint or in middleware after UsePlatformAuth.");
            o.UseSqlServer(request.IsImpersonating ? connections.Platform : connections.App)
                .AddInterceptors(sp.GetRequiredService<PermissionInvalidationInterceptor>(), new ImpersonationWriteGuard(request, sp.GetRequiredService<IHttpContextAccessor>()));
        });
        services.AddSingleton<ImpersonationAudit>();
        services.AddSingleton<ImpersonationSessions>();

        // Dashboards and reports (Plan 3 Task 17): a read-only, never-tracking context on ConnectionStrings:Reporting when set (same
        // dp_app login, ApplicationIntent=ReadOnly), else App. It carries the request's tenant into SESSION_CONTEXT exactly like the
        // context above (TenantSessionInterceptor, per instance), so RLS filters as the request's tenant; an impersonating operator
        // reads through Platform, as above. Same ordering contract: resolve it only in endpoints. Never pooled.
        services.AddDbContext<ReportingDbContext>((sp, o) =>
        {
            var request = sp.GetRequiredService<RequestTenantContext>();
            if (!request.TenantResolved && sp.GetRequiredService<IHttpContextAccessor>().HttpContext is not null)
                throw new InvalidOperationException(
                    "The request's ReportingDbContext was resolved before tenant resolution ran, so its login cannot be chosen yet. "
                    + "Resolve it in an endpoint or in middleware after UsePlatformAuth.");
            o.UseSqlServer(request.IsImpersonating ? connections.Platform : connections.ReportingOrApp)
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
        });

        // Background-style readers (settings cache, key store, status checks) get a NEW context bound to the tenant they ask for. It carries
        // no request info (its audit rows could not name an impersonating operator), so while the current request impersonates, every
        // write on it is refused (Plan 5 Task 6), session or not.
        services.AddSingleton<Func<Guid, PlatformDbContext>>(sp =>
        {
            var appOptions = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlServer(connections.App)
                .AddInterceptors(sp.GetRequiredService<PermissionInvalidationInterceptor>(),
                    ImpersonationWriteGuard.ForDetachedContexts(sp.GetRequiredService<IHttpContextAccessor>()))
                .Options;
            return tenantId => new PlatformDbContext(appOptions, new FixedTenantContext(tenantId));
        });

        services.AddSingleton<PermissionCache>();
        services.AddScoped<PermissionService>();
        services.AddScoped<IPermissionService>(sp => sp.GetRequiredService<PermissionService>());
        services.AddScoped<RooftopScope>();
        services.AddScoped<IRooftopScope>(sp => sp.GetRequiredService<RooftopScope>());

        services.AddSingleton(_ => configuration.GetSection(RedisOptions.SectionName).Get<RedisOptions>() ?? new RedisOptions());
        services.AddSingleton<IConnectionMultiplexer>(sp => ConnectionMultiplexer.Connect(sp.GetRequiredService<RedisOptions>().ToConfiguration()));
        services.AddSingleton(sp => new RedisKeys(sp.GetRequiredService<RedisOptions>()));
        services.AddSingleton<CacheInvalidation>();
        services.AddSingleton<ITenantSettingsCache, TenantSettingsCache>();
        // The settings catalog (built here, so a secret-like key fails startup) and its single write path (Plan 4 Task 3).
        services.AddSettings();
        services.AddSingleton<IDistributedLock, RedisDistributedLock>();
        services.AddSingleton<IRateLimiter, RedisRateLimiter>();

        // The KEK provider comes from Security:Kek:Provider: Azure Key Vault in real deployments, the local KEK in Development/Test
        // (see KeyEncryptionSetup; StartupValidation has already checked the settings).
        services.AddKeyEncryption(configuration);
        services.AddSingleton(sp => new DataKeyStore(
            sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IFieldEncryptor, AesGcmFieldEncryptor>();
        services.AddScoped<SensitiveFieldReader>();
        // People data encryption (Task 2): the one reader and the one writer of people's encrypted names and addresses. Refuses to start
        // where Unicode normalisation does not compose (no ICU).
        services.AddPeopleDirectory();
        // Refuse to run on a database that is missing migrations of this build; serve nothing until that is known (SchemaGateMiddleware).
        services.AddSchemaStartupCheck(new SchemaCheckOptions(connections.App));
        // People data encryption Task 7: refuse to start on a database before rollout step (c).
        services.AddHostedService<PeopleSchemaStartupCheck>();

        // No RabbitMQ connection (ruling R18): the API writes events to the outbox; the Workers relay publishes them.
        return services;
    }

    private sealed record FixedTenantContext(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
