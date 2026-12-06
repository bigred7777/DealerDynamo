using DealerPlatform.Api.Realtime;
using DealerPlatform.Caching;
using DealerPlatform.Crm;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Workers.Handlers;
using DealerPlatform.Workers.Scheduling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers generic host: <see cref="OutboxRelay"/> (dp_relay), <see cref="ConsumerHost"/> with every registered
/// <see cref="IIntegrationEventHandler"/> (dp_app, one scope and tenant per message) and <see cref="SchedulerHost"/> with every registered
/// <see cref="IScheduledJobHandler"/> (claims as dp_scheduler; handlers run on dp_app, one scope and tenant per job), plus SignalR in send-only mode over the Redis
/// backplane (<see cref="RealtimeSetup.AddPlatformSignalR"/>), and the broker health check (<see cref="BrokerHealth"/>). Configuration keys are the API's: <c>ConnectionStrings:App</c>,
/// <c>ConnectionStrings:Relay</c>, <c>ConnectionStrings:Scheduler</c>, <c>RabbitMq</c>, <c>Redis</c>, plus <c>OutboxRelay</c>, <c>Consumers</c>
/// and <c>Scheduler</c>.
/// </summary>
public static class WorkersHost
{
    /// <summary>The configured builder. <paramref name="settings"/> override every other configuration source (tests).</summary>
    public static HostApplicationBuilder CreateBuilder(string[] args, IEnumerable<KeyValuePair<string, string?>>? settings = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ApplicationName = typeof(WorkersHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        if (settings is not null)
            builder.Configuration.AddInMemoryCollection(settings);

        // Outside Development/Test, development defaults (Redis on localhost, no broker URI) refuse to start (M1).
        WorkersStartupValidation.Validate(builder.Configuration, builder.Environment);

        // JSON logs; scopes carry TenantId, CorrelationId and MessageId (never PII or payloads).
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o =>
        {
            o.IncludeScopes = true;
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        });

        // DI mistakes fail at startup, in every environment.
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true }));
        builder.Services.AddWorkerServices(builder.Configuration);
        return builder;
    }

    /// <summary>Registers the relay, the consumers, the job scheduler and their handlers, and the send-only SignalR backplane.</summary>
    public static IServiceCollection AddWorkerServices(this IServiceCollection services, IConfiguration configuration)
    {
        var connections = WorkersConnectionStrings.From(configuration);
        services.TryAddSingleton(TimeProvider.System);

        var rabbit = configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>() ?? new RabbitMqOptions();
        services.AddSingleton(_ => configuration.GetSection(RedisOptions.SectionName).Get<RedisOptions>() ?? new RedisOptions());

        // Consumers and the relay on separate broker connections: a broker that blocks publishers (resource alarm) must not
        // also stall consumption.
        services.AddSingleton(new RabbitMqOptions { Uri = rabbit.Uri, ClientName = rabbit.ClientName + "-consumers" });
        services.AddSingleton<RabbitMqConnection>();
        var relayOptions = configuration.GetSection(OutboxRelayOptions.SectionName).Get<OutboxRelayOptions>() ?? new OutboxRelayOptions();
        services.AddKeyedSingleton(RelayKey, (_, _) => new RabbitMqConnection(new RabbitMqOptions { Uri = rabbit.Uri, ClientName = rabbit.ClientName + "-relay" }));
        services.AddKeyedSingleton(RelayKey, (sp, _) => new EventPublisher(sp.GetRequiredKeyedService<RabbitMqConnection>(RelayKey)));
        services.AddHostedService(sp => new OutboxRelay(
            sp.GetRequiredKeyedService<EventPublisher>(RelayKey), connections.Relay, relayOptions, sp.GetRequiredService<ILogger<OutboxRelay>>()));

        services.AddConsumerHost(connections.App, o => configuration.GetSection(ConsumerOptions.SectionName).Bind(o));
        services.AddIntegrationEventHandler<RealtimeNotificationHandler>();

        // Consumers and job handlers can schedule follow-up jobs in their own transaction.
        services.AddJobScheduler();
        // Job scopes reuse the consumers' per-scope MessageTenantContext and dp_app PlatformDbContext (AddConsumerHost above).
        // Without the dp_scheduler login (Development/Test only; WorkersStartupValidation) no job runs.
        if (connections.Scheduler is { } scheduler)
            services.AddSchedulerHost(scheduler, o => configuration.GetSection(SchedulerOptions.SectionName).Bind(o));

        // The CRM module's handlers and services (ruling R7: each Plan 3 task extends AddCrmWorkers).
        services.AddCrmWorkers();

        services.AddPlatformSignalR();
        services.AddBrokerHealthCheck();
        return services;
    }

    private const string RelayKey = "relay";
}
