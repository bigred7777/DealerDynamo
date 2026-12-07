using DealerPlatform.Crm.Messaging.Providers;
using DealerPlatform.Data.Integration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// Provider settings (spec 7.2, Plan 4 Task 6). Which provider a send uses comes from the connection table
/// (<see cref="IMessagingProviderResolver"/>), not from configuration. At startup <see cref="Validate"/> checks only that
/// <see cref="EmailProviderKey"/> and <see cref="SmsProviderKey"/>, when set, name a known provider (<see cref="ProviderKind"/>,
/// case-insensitive) and that <see cref="MessagingProviderOptions.ForceLoggingKey"/>, when set, is a boolean; a bad value stops the host
/// with a message naming the setting, never its value (a mistyped value may be a credential pasted into the wrong place). The platform
/// settings a real provider needs are checked lazily, the first time a connection on that provider is resolved
/// (<see cref="ValidatePlatform"/>).
/// </summary>
public static class MessagingProviders
{
    public const string EmailProviderKey = "Crm:Email:Provider";
    public const string SmsProviderKey = "Crm:Sms:Provider";
    public const string Logging = "Logging";

    /// <summary>
    /// The platform-level settings (Key Vault or configuration, never the DB) each real provider needs before its first send. Each provider
    /// task adds its own keys here (Plan 4 Tasks 9, 11-13); none is required yet.
    /// </summary>
    public static IReadOnlyDictionary<ProviderKind, IReadOnlyList<string>> PlatformSettings { get; } = new Dictionary<ProviderKind, IReadOnlyList<string>>
    {
        [ProviderKind.Logging] = [],
        [ProviderKind.Twilio] = [],
        [ProviderKind.SendGrid] = [],
    };

    /// <exception cref="InvalidOperationException">A provider setting names an unknown provider, or the kill switch is not a boolean.</exception>
    public static void Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var key in new[] { EmailProviderKey, SmsProviderKey })
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value) && !IsKnownProvider(value.Trim()))
                throw new InvalidOperationException(
                    $"Setting '{key}' names an unknown provider. Known providers: {string.Join(", ", Enum.GetNames<ProviderKind>())} (or leave the setting unset).");
        }

        MessagingProviderOptions.ReadForceLogging(configuration);
    }

    /// <summary>A provider name (case-insensitive), not a number.</summary>
    private static bool IsKnownProvider(string value) =>
        Enum.GetNames<ProviderKind>().Contains(value, StringComparer.OrdinalIgnoreCase);

    /// <summary>Checks the platform settings <paramref name="provider"/> needs (<see cref="PlatformSettings"/>); names a missing setting, never a value.</summary>
    /// <exception cref="MessagingProviderConfigurationException">A required platform setting is not set.</exception>
    public static void ValidatePlatform(IConfiguration configuration, ProviderKind provider)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var key in PlatformSettings.GetValueOrDefault(provider) ?? [])
        {
            if (string.IsNullOrWhiteSpace(configuration[key]))
                throw new MessagingProviderConfigurationException(provider, key,
                    $"Setting '{key}' is required because a messaging connection uses provider '{provider}' (environment variable {key.Replace(":", "__", StringComparison.Ordinal)} or Key Vault).");
        }
    }

    /// <summary>
    /// Validates the settings, then registers the logging providers as the singleton (unkeyed) <see cref="IEmailProvider"/> and
    /// <see cref="ISmsProvider"/>, the <see cref="MessagingProviderOptions"/> (from the host's configuration and environment) and the
    /// <see cref="IMessagingProviderResolver"/>. Real adapters are registered by their own tasks as keyed services under their
    /// <see cref="ProviderKind"/>.
    /// </summary>
    public static IServiceCollection AddMessagingProviders(this IServiceCollection services, IConfiguration configuration)
    {
        Validate(configuration);
        services.TryAddSingleton<IEmailProvider, LoggingEmailProvider>();
        services.TryAddSingleton<ISmsProvider, LoggingSmsProvider>();
        services.TryAddSingleton(sp => MessagingProviderOptions.From(sp.GetRequiredService<IConfiguration>(), sp.GetService<IHostEnvironment>()));
        services.TryAddSingleton<MessagingProviderAdapters>();
        services.TryAddSingleton<IMessagingProviderResolver, MessagingProviderResolver>();
        // Fix round 1 (M8): the kill switch on outside Development is announced once at startup.
        services.AddHostedService<MessagingProviderStartupWarning>();
        return services;
    }
}
