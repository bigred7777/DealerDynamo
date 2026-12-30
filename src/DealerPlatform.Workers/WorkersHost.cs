using DealerPlatform.Api.Realtime;
using DealerPlatform.Caching;
using DealerPlatform.Crm;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Identity.Schema;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Messaging.Scheduling;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Settings;
using DealerPlatform.Workers.Handlers;
using DealerPlatform.Workers.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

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

        // Refuse to run on a database that is missing migrations of this build; hold the whole start until that is known, so the relay, the
        // consumers and the scheduler below never run on a schema that was not checked.
        services.AddSchemaStartupCheck(new SchemaCheckOptions(connections.App) { HoldStart = true });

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

        services.AddConsumerHost(connections.App, o => ConsumerOptionsConfiguration.Bind(configuration, o));
        services.AddIntegrationEventHandler<RealtimeNotificationHandler>();

        // Consumers and job handlers can schedule follow-up jobs in their own transaction.
        services.AddJobScheduler();
        // Job scopes reuse the consumers' per-scope MessageTenantContext and dp_app PlatformDbContext (AddConsumerHost above).
        // Without the dp_scheduler login (Development/Test only; WorkersStartupValidation) no job runs.
        if (connections.Scheduler is { } scheduler)
            services.AddSchedulerHost(scheduler, o => configuration.GetSection(SchedulerOptions.SectionName).Bind(o));

        // Tenant settings (lead SLA minutes, later time zones) read as in the API: local copy -> Redis -> SQL as the tenant (dp_app).
        services.AddWorkerTenantSettings(connections.App);

        // Field encryption, wired as in the API (Plan 4 Task 5: ConnectionSecretReader decrypts provider connection secrets here too). The KEK
        // comes from Security:Kek:Provider (KeyEncryptionSetup); nothing contacts it until the first decrypt. Data keys are read as the tenant (dp_app).
        services.AddKeyEncryption(configuration);
        services.TryAddSingleton(sp => new DataKeyStore(
            sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton<IFieldEncryptor, AesGcmFieldEncryptor>();
        services.AddPeopleDirectory();
        // People data encryption Task 7: refuse to start on a database before rollout step (c).
        services.AddHostedService<PeopleSchemaStartupCheck>();

        // The settings catalog, entitlements and effective values (Plan 4 Task 6: the sending gate reads EffectiveSettings). Needs the
        // ITenantSettingsCache and the Func<Guid, PlatformDbContext> registered above.
        services.AddSettings();

        // Plan 4 Task 8 (fix round 1, I1): new contexts on the kill switch's own login (dp_killswitch: dp_app plus UPDATE of an entitlement's end),
        // for the third-party consent kill switch only. The Workers hold no dp_platform login. Without ConnectionStrings:KillSwitch
        // (Development/Test only; WorkersStartupValidation) that job fails and retries.
        services.TryAddSingleton(_ => new KillSwitchContexts(connections.KillSwitch is { } killSwitch
            ? TenantContexts(killSwitch)
            : _ => throw new InvalidOperationException(
                $"Connection string '{WorkersConnectionStrings.KillSwitchName}' is not configured: the third-party consent kill switch cannot end an entitlement.")));
        // Final fix wave (F9): outside Development/Test the host refuses to start unless that login can end an entitlement.
        services.AddHostedService<KillSwitchStartupCheck>();

        // The CRM module's handlers and services (ruling R7: each Plan 3 task extends AddCrmWorkers).
        services.AddCrmWorkers(configuration);

        services.AddPlatformSignalR();
        services.AddBrokerHealthCheck();
        return services;
    }

    private const string RelayKey = "relay";

    /// <summary>
    /// <see cref="ITenantSettingsCache"/> for handlers (Plan 3 Task 7), wired as the API wires it: a platform Redis connection (fails
    /// fast while Redis is down; the cache then reads SQL), the invalidation subscriber, and a factory of NEW, never pooled dp_app contexts
    /// bound to the tenant asked for. Separate from SignalR's backplane connection.
    /// </summary>
    internal static IServiceCollection AddWorkerTenantSettings(this IServiceCollection services, string appConnectionString)
    {
        services.TryAddSingleton<IConnectionMultiplexer>(sp => ConnectionMultiplexer.Connect(sp.GetRequiredService<RedisOptions>().ToConfiguration()));
        services.TryAddSingleton(sp => new RedisKeys(sp.GetRequiredService<RedisOptions>()));
        services.TryAddSingleton<CacheInvalidation>();
        services.TryAddSingleton<Func<Guid, PlatformDbContext>>(_ =>
        {
            var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(appConnectionString).Options;
            return tenantId => new PlatformDbContext(options, new FixedTenantContext(tenantId));
        });
        services.TryAddSingleton<ITenantSettingsCache, TenantSettingsCache>();
        return services;
    }

    /// <summary>A factory of NEW, never pooled contexts on <paramref name="connectionString"/>, bound to the tenant asked for.</summary>
    private static Func<Guid, PlatformDbContext> TenantContexts(string connectionString)
    {
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(connectionString).Options;
        return tenantId => new PlatformDbContext(options, new FixedTenantContext(tenantId));
    }

    private sealed record FixedTenantContext(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
