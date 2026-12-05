using DealerPlatform.Api.Auth;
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
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(connections.App));

        // Background-style readers (settings cache, key store, status checks) get a NEW context bound to the tenant they ask for.
        var appOptions = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connections.App).Options;
        services.AddSingleton<Func<Guid, PlatformDbContext>>(_ => tenantId => new PlatformDbContext(appOptions, new FixedTenantContext(tenantId)));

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
