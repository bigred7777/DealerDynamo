using DealerPlatform.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers' broker check (ruling R18 moved it here from the API, which never publishes): check <c>rabbitmq</c> opens (or reuses)
/// the consumers' connection. With <c>schema</c> (SchemaStartupCheck) these are the Workers' checks. The Workers host has no HTTP endpoint, so <see cref="BrokerHealthLogPublisher"/> logs a warning
/// whenever the periodic report is not healthy; an orchestrator probe can resolve <see cref="HealthCheckService"/> the same way.
/// Results carry no exception or connection detail (the URI holds credentials): only the error type is logged.
/// </summary>
public static partial class BrokerHealth
{
    public const string CheckName = "rabbitmq";

    public static IServiceCollection AddBrokerHealthCheck(this IServiceCollection services)
    {
        services.AddHealthChecks().Add(new HealthCheckRegistration(
            CheckName, sp => new RabbitMqHealthCheck(sp.GetRequiredService<RabbitMqConnection>(), sp.GetRequiredService<ILogger<RabbitMqHealthCheck>>()),
            HealthStatus.Unhealthy, ["ready"], TimeSpan.FromSeconds(5)));
        services.AddSingleton<IHealthCheckPublisher, BrokerHealthLogPublisher>();
        return services;
    }

    internal sealed partial class RabbitMqHealthCheck(RabbitMqConnection connection, ILogger<RabbitMqHealthCheck> logger) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            try
            {
                return (await connection.GetAsync(ct)).IsOpen ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("RabbitMQ connection is not open.");
            }
            catch (Exception e)
            {
                LogUnreachable(logger, e.GetType().Name);
                return HealthCheckResult.Unhealthy("RabbitMQ is unreachable.");
            }
        }

        [LoggerMessage(Level = LogLevel.Debug, Message = "RabbitMQ health check failed ({ErrorType})")]
        private static partial void LogUnreachable(ILogger logger, string errorType);
    }

    internal sealed partial class BrokerHealthLogPublisher(ILogger<BrokerHealthLogPublisher> logger) : IHealthCheckPublisher
    {
        public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
        {
            foreach (var (name, entry) in report.Entries)
                if (entry.Status != HealthStatus.Healthy)
                    LogNotHealthy(logger, name, entry.Status.ToString());
            return Task.CompletedTask;
        }

        [LoggerMessage(Level = LogLevel.Warning, Message = "Health check {Check} is {Status}")]
        private static partial void LogNotHealthy(ILogger logger, string check, string status);
    }
}
