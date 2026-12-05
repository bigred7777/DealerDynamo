using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Caching;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging;
using DealerPlatform.Security.Encryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;

namespace DealerPlatform.Api.Hosting;

/// <summary>Registers the data, caching, encryption and messaging services the API uses.</summary>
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
        // While impersonating, ImpersonationWriteGuard makes the context refuse every write (read-only support access).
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
                .AddInterceptors(sp.GetRequiredService<PermissionInvalidationInterceptor>(), new ImpersonationWriteGuard(request));
        });
        services.AddSingleton<ImpersonationAudit>();

        // Background-style readers (settings cache, key store, status checks) get a NEW context bound to the tenant they ask for.
        services.AddSingleton<Func<Guid, PlatformDbContext>>(sp =>
        {
            var appOptions = new DbContextOptionsBuilder<PlatformDbContext>()
                .UseSqlServer(connections.App).AddInterceptors(sp.GetRequiredService<PermissionInvalidationInterceptor>()).Options;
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
        services.AddSingleton<IDistributedLock, RedisDistributedLock>();
        services.AddSingleton<IRateLimiter, RedisRateLimiter>();

        // LocalKeyEncryptionKeyProvider refuses Production: a KMS-backed provider must replace it before a Production deploy.
        services.AddSingleton<IKeyEncryptionKeyProvider, LocalKeyEncryptionKeyProvider>();
        services.AddSingleton(sp => new DataKeyStore(
            sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IFieldEncryptor, AesGcmFieldEncryptor>();
        services.AddScoped<SensitiveFieldReader>();

        services.AddSingleton(_ => configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>() ?? new RabbitMqOptions());
        services.AddSingleton<RabbitMqConnection>();
        return services;
    }

    private sealed record FixedTenantContext(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
