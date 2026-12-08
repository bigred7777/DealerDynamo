using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Messaging;
using DealerPlatform.Security.Encryption;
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
/// (<see cref="CampaignSendOptions.From"/>), then (final fix wave T14) <c>Crm:Onboarding:ReconcileBatchSize</c>, <c>Crm:ThirdPartyConsent:*</c> and
/// <c>Crm:Sending:*</c>. Plan 4 Task 15: then <c>Webhooks:PublicBaseUrl</c> when set (<see cref="MessagingProviders.ValidatePublicBaseUrl"/>:
/// https and not a loopback outside Development and Test), and last the key-encryption key settings (<c>Security:Kek:*</c>,
/// <see cref="KeyEncryptionSetup.Read"/>), exactly as the API checks them: outside Development and Test a provider must be chosen.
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
        // Final fix wave (T14): the Workers' job settings are checked here, in every environment, not on the first job that reads them.
        Crm.Onboarding.OnboardingReconcilerJobHandler.BatchSize(configuration);
        ThirdPartyConsentOptions.From(configuration);
        Crm.Messaging.Sending.SendOptions.From(configuration);
        // Plan 4 Task 15: the Twilio status callback origin, when set (required lazily by the first Twilio send): https and not a loopback outside
        // Development and Test, as the API checks it.
        MessagingProviders.ValidatePublicBaseUrl(configuration, developmentOrTest);
        // Plan 4 Task 15 (carried requirement 1): the Workers decrypt provider connection secrets (ConnectionSecretReader), so they choose their
        // key-encryption key exactly as the API does, last and in every environment: outside Development and Test a provider is required, and the
        // local KEK only with Security:AllowLocalKek. Settings only, no network (Key Vault is first contacted on the first unwrap); the message
        // names the setting, never a value.
        KeyEncryptionSetup.Read(configuration, environment);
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
