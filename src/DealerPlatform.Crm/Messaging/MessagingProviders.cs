using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// Provider selection (spec 8): <see cref="EmailProviderKey"/> and <see cref="SmsProviderKey"/> may only be <see cref="Logging"/>
/// (case-insensitive) or unset (= <see cref="Logging"/>). Anything else stops the host at startup with a message naming the setting,
/// never its value (a mistyped value may be a credential pasted into the wrong place).
/// </summary>
public static class MessagingProviders
{
    public const string EmailProviderKey = "Crm:Email:Provider";
    public const string SmsProviderKey = "Crm:Sms:Provider";
    public const string Logging = "Logging";

    /// <exception cref="InvalidOperationException">A provider setting names something other than <see cref="Logging"/>.</exception>
    public static void Validate(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        foreach (var key in new[] { EmailProviderKey, SmsProviderKey })
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value.Trim(), Logging, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Setting '{key}' names an unsupported provider. The only provider available is '{Logging}' (or leave the setting unset).");
        }
    }

    /// <summary>Validates the settings, then registers the logging providers as the singleton <see cref="IEmailProvider"/> and <see cref="ISmsProvider"/>.</summary>
    public static IServiceCollection AddMessagingProviders(this IServiceCollection services, IConfiguration configuration)
    {
        Validate(configuration);
        services.TryAddSingleton<IEmailProvider, LoggingEmailProvider>();
        services.TryAddSingleton<ISmsProvider, LoggingSmsProvider>();
        return services;
    }
}
