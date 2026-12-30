using System.Text.Json;
using DealerPlatform.Api.Auth;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using StackExchange.Redis;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// <c>/health/live</c>: the process answers (no dependency checks). <c>/health/ready</c> (ruling R18): the app (dp_app), identity
/// (dp_identity) and platform (dp_platform) logins must answer (Unhealthy: HTTP 503, the instance leaves rotation); Redis is
/// reported Degraded when unreachable (HTTP 200: the API keeps serving through its SQL fallbacks and fail-open limits, so a Redis
/// outage must not take every instance out of rotation). RabbitMQ is not checked: the API never publishes (the outbox relay in the
/// Workers process does, and Workers checks the broker). <c>schema</c> (<c>SchemaStartupCheck</c>, registered with it) is Unhealthy until every
/// migration of this build is known to be applied. Anonymous; the response names each check and its status only, never an
/// exception message or connection detail.
/// </summary>
public static class HealthChecks
{
    private const string Ready = "ready";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public static IServiceCollection AddPlatformHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .Add(new HealthCheckRegistration("sql-app", sp => new SqlHealthCheck(sp.GetRequiredService<ApiConnectionStrings>().App), HealthStatus.Unhealthy, [Ready], Timeout))
            .Add(new HealthCheckRegistration("sql-identity", sp => new SqlHealthCheck(sp.GetRequiredService<ApiConnectionStrings>().Identity), HealthStatus.Unhealthy, [Ready], Timeout))
            .Add(new HealthCheckRegistration("sql-platform", sp => new SqlHealthCheck(sp.GetRequiredService<ApiConnectionStrings>().Platform), HealthStatus.Unhealthy, [Ready], Timeout))
            .Add(new HealthCheckRegistration("redis", sp => new RedisHealthCheck(sp.GetRequiredService<IConnectionMultiplexer>()), HealthStatus.Degraded, [Ready], Timeout));
        return services;
    }

    public static void MapPlatformHealthChecks(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false, ResponseWriter = WriteAsync })
            .AllowAnonymous().SkipTenantResolution();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = r => r.Tags.Contains(Ready), ResponseWriter = WriteAsync })
            .AllowAnonymous().SkipTenantResolution();
    }

    private static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json";
        context.Response.Headers.CacheControl = "no-store";
        return JsonSerializer.SerializeAsync(context.Response.Body, new
        {
            status = report.Status.ToString(),
            checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString(), durationMs = (int)e.Value.Duration.TotalMilliseconds }),
        }, cancellationToken: context.RequestAborted);
    }

    private sealed class SqlHealthCheck(string connectionString) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            try
            {
                await using var connection = new SqlConnection(connectionString);
                await connection.OpenAsync(ct);
                await using var command = new SqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(ct);
                return HealthCheckResult.Healthy();
            }
            catch (Exception e) when (e is SqlException or InvalidOperationException or OperationCanceledException)
            {
                return HealthCheckResult.Unhealthy("SQL Server is unreachable.", e);
            }
        }
    }

    private sealed class RedisHealthCheck(IConnectionMultiplexer redis) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
        {
            try
            {
                await redis.GetDatabase().PingAsync();
                return HealthCheckResult.Healthy();
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                // Degraded, not Unhealthy: the API serves without Redis (its registration's failure status is Degraded too, for timeouts).
                return HealthCheckResult.Degraded("Redis is unreachable.", e);
            }
        }
    }
}
