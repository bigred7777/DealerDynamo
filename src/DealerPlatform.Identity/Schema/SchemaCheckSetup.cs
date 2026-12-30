using DealerPlatform.Security.People;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace DealerPlatform.Identity.Schema;

public static class SchemaCheckSetup
{
    /// <summary>
    /// Registers <see cref="SchemaStartupCheck"/>, its <see cref="SchemaGate"/> and the health check <c>schema</c> (tag <c>ready</c>). The host
    /// must register the <c>Func&lt;Guid, PlatformDbContext&gt;</c> of dealership contexts on the app login.
    /// </summary>
    public static IServiceCollection AddSchemaStartupCheck(this IServiceCollection services, SchemaCheckOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        services.AddSingleton(options);
        services.AddSingleton<SchemaGate>();
        services.AddHostedService<SchemaStartupCheck>();
        services.AddHealthChecks().Add(new HealthCheckRegistration(SchemaStartupCheck.HealthCheckName,
            sp => new SchemaHealthCheck(sp.GetRequiredService<SchemaGate>()), HealthStatus.Unhealthy, ["ready"]));
        return services;
    }

    /// <summary>Healthy once the schema is verified current, else Unhealthy. Reads this process's state only; an outage later is the SQL checks' to report.</summary>
    private sealed class SchemaHealthCheck(SchemaGate gate) : IHealthCheck
    {
        public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(gate.IsCurrent ? HealthCheckResult.Healthy() : HealthCheckResult.Unhealthy("The database's schema is not verified."));
    }
}
