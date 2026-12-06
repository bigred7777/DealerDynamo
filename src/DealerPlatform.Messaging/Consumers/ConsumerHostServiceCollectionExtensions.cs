using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Messaging.Consumers;

/// <summary>DI registration of <see cref="ConsumerHost"/>, its per-message tenant context and its handlers.</summary>
public static class ConsumerHostServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="ConsumerHost"/> as a hosted service with everything a message scope needs: <see cref="MessageTenantContext"/>
    /// (SCOPED, one per message; also <see cref="ITenantContext"/> and <see cref="ICorrelationContext"/>) and a non-pooled
    /// <see cref="PlatformDbContext"/> on <paramref name="appConnectionString"/> (dp_app: RLS applies, the tenant comes from the
    /// message). The host also needs a singleton <see cref="RabbitMqConnection"/>. Add handlers with
    /// <see cref="AddIntegrationEventHandler{THandler}"/>; every registered handler gets its own queue.
    /// </summary>
    public static IServiceCollection AddConsumerHost(
        this IServiceCollection services, string appConnectionString, Action<ConsumerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(appConnectionString);

        var options = new ConsumerOptions();
        configure?.Invoke(options);
        options.Validate(); // at startup, before any consumer runs
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);

        services.AddScoped<MessageTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        // Never pooled: the tenant interceptor is per instance (global constraint).
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(appConnectionString));

        services.AddHostedService<ConsumerHost>();
        return services;
    }

    /// <summary>Adds a stateless (singleton) handler; <see cref="ConsumerHost"/> consumes its queue "dp.{Name}".</summary>
    public static IServiceCollection AddIntegrationEventHandler<THandler>(this IServiceCollection services)
        where THandler : class, IIntegrationEventHandler
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IIntegrationEventHandler, THandler>());
        return services;
    }
}
