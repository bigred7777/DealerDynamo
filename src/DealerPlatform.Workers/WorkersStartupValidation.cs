using DealerPlatform.Caching;
using DealerPlatform.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers' counterpart of the API's startup validation (M1): outside the Development and Test environments the host refuses to
/// start, with a message naming the setting (never its value), when <c>Redis:ConnectionString</c> is not set, <c>Redis:Environment</c>
/// is missing or <c>dev</c>, <c>RabbitMq:Uri</c> is not an absolute amqp:// or amqps:// URI, or <c>ConnectionStrings:Scheduler</c> is
/// not set (without it no scheduled job would ever run). The App and Relay connection strings are checked in every environment by
/// <see cref="WorkersConnectionStrings"/>.
/// </summary>
public static class WorkersStartupValidation
{
    /// <exception cref="InvalidOperationException">A setting is missing or still a development default.</exception>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        if (environment.IsDevelopment() || environment.IsEnvironment("Test"))
            return;

        var redis = configuration.GetSection(RedisOptions.SectionName);
        RedisOptions.RequireExplicit(redis[nameof(RedisOptions.ConnectionString)], redis[nameof(RedisOptions.Environment)]);
        RabbitMqOptions.RequireValidUri(configuration[$"{RabbitMqOptions.SectionName}:{nameof(RabbitMqOptions.Uri)}"]);
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(WorkersConnectionStrings.SchedulerName)))
            throw new InvalidOperationException(
                $"Setting 'ConnectionStrings:{WorkersConnectionStrings.SchedulerName}' is required outside Development: the dp_scheduler login of the job scheduler " +
                $"(environment variable ConnectionStrings__{WorkersConnectionStrings.SchedulerName} or user secrets).");
    }
}
