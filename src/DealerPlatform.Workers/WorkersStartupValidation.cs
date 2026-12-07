using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Messaging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers' counterpart of the API's startup validation (M1): outside the Development and Test environments the host refuses to
/// start, with a message naming the setting (never its value), when <c>Redis:ConnectionString</c> is not set, <c>Redis:Environment</c>
/// is missing or <c>dev</c>, <c>RabbitMq:Uri</c> is not an absolute amqp:// or amqps:// URI, <c>ConnectionStrings:Scheduler</c> is
/// not set (without it no scheduled job would ever run), or <c>ConnectionStrings:KillSwitch</c> is not set (Plan 4 Task 8: the dp_killswitch
/// login; without it the third-party consent kill switch could not end an entitlement). The App and Relay connection strings are checked in every environment by
/// <see cref="WorkersConnectionStrings"/>. The unsubscribe link settings (<c>Crm:Unsubscribe:*</c>, Task 16: campaign batches issue the tokens)
/// are checked last, in every environment, by <see cref="UnsubscribeOptions.Validate"/>, then the campaign job's <c>Crm:Campaigns</c>
/// (<see cref="CampaignSendOptions.From"/>).
/// </summary>
public static class WorkersStartupValidation
{
    /// <exception cref="InvalidOperationException">A setting is missing or still a development default.</exception>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var developmentOrTest = environment.IsDevelopment() || environment.IsEnvironment("Test");
        if (!developmentOrTest)
            ValidateDeployed(configuration);
        UnsubscribeOptions.Validate(configuration, developmentOrTest);
        CampaignSendOptions.From(configuration);
    }

    private static void ValidateDeployed(IConfiguration configuration)
    {
        var redis = configuration.GetSection(RedisOptions.SectionName);
        RedisOptions.RequireExplicit(redis[nameof(RedisOptions.ConnectionString)], redis[nameof(RedisOptions.Environment)]);
        RabbitMqOptions.RequireValidUri(configuration[$"{RabbitMqOptions.SectionName}:{nameof(RabbitMqOptions.Uri)}"]);
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(WorkersConnectionStrings.SchedulerName)))
            throw new InvalidOperationException(
                $"Setting 'ConnectionStrings:{WorkersConnectionStrings.SchedulerName}' is required outside Development: the dp_scheduler login of the job scheduler " +
                $"(environment variable ConnectionStrings__{WorkersConnectionStrings.SchedulerName} or user secrets).");
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString(WorkersConnectionStrings.KillSwitchName)))
            throw new InvalidOperationException(
                $"Setting 'ConnectionStrings:{WorkersConnectionStrings.KillSwitchName}' is required outside Development: the dp_killswitch login the third-party " +
                $"consent kill switch ends entitlements with (environment variable ConnectionStrings__{WorkersConnectionStrings.KillSwitchName} or user secrets).");
    }
}
