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
    /// Plan 4 Task 9 (spec 7.4): the API's public origin, the base of every provider callback URL (Twilio signs the exact URL it was given,
    /// so signatures are checked against this, never against forwarded headers). An absolute http(s) URL without a query or fragment.
    /// </summary>
    public const string WebhooksPublicBaseUrlKey = "Webhooks:PublicBaseUrl";

    /// <summary>
    /// Plan 4 Task 11 (spec 7.3/7.4): the SendGrid parent account's API key, used only <c>on-behalf-of</c> a dealer's subuser to clear its
    /// unsubscribe and bounce suppressions after a re-opt-in. Platform-level: Key Vault or environment, never the DB or the repo.
    /// </summary>
    public const string SendGridParentApiKeyKey = "SendGrid:ParentApiKey";

    /// <summary>
    /// The platform-level settings (Key Vault or configuration, never the DB) each real provider needs before its first send. Each provider
    /// task adds its own keys here (Plan 4 Tasks 9, 11-13). Twilio (Task 9): <see cref="WebhooksPublicBaseUrlKey"/> (status callback URLs).
    /// SendGrid (Task 11): <see cref="SendGridParentApiKeyKey"/> (a host that sends SendGrid email must be able to lift the suppressions a
    /// re-opt-in clears; the send itself uses the subuser key from the connection secret).
    /// </summary>
    public static IReadOnlyDictionary<ProviderKind, IReadOnlyList<string>> PlatformSettings { get; } = new Dictionary<ProviderKind, IReadOnlyList<string>>
    {
        [ProviderKind.Logging] = [],
        [ProviderKind.Twilio] = [WebhooksPublicBaseUrlKey],
        [ProviderKind.SendGrid] = [SendGridParentApiKeyKey],
    };

    /// <summary>
    /// Plan 4 Task 12 (spec 7.3, ruling 3): the Twilio parent (ISV) account's SID and auth token, used only by onboarding provisioning to create,
    /// find and read dealer subaccounts. Platform-level: Key Vault or environment, never the DB or the repo.
    /// </summary>
    public const string TwilioParentAccountSidKey = "Twilio:Parent:AccountSid";

    /// <inheritdoc cref="TwilioParentAccountSidKey"/>
    public const string TwilioParentAuthTokenKey = "Twilio:Parent:AuthToken";

    /// <summary>
    /// Plan 4 Task 12 (optional): the parent account's approved primary Trust Hub customer profile (a <c>BU…</c> SID), assigned to each dealer's
    /// secondary customer profile when set (Twilio's ISV flow). Not a secret.
    /// </summary>
    public const string TwilioPrimaryCustomerProfileSidKey = "Twilio:Parent:PrimaryCustomerProfileSid";

    /// <summary>
    /// Plan 4 Task 12: the platform settings onboarding provisioning needs per provider, checked lazily by the provisioning service (its ops
    /// actions answer 503 <c>twilio-parent-not-configured</c> while one is missing). Kept apart from <see cref="PlatformSettings"/> on purpose: a
    /// host that only sends (the Workers) never needs the parent credentials, so it is not given them (least privilege; the reconciler polls
    /// with each dealer's own subaccount credentials).
    /// </summary>
    public static IReadOnlyDictionary<ProviderKind, IReadOnlyList<string>> ProvisioningSettings { get; } = new Dictionary<ProviderKind, IReadOnlyList<string>>
    {
        [ProviderKind.Logging] = [],
        [ProviderKind.Twilio] = [TwilioParentAccountSidKey, TwilioParentAuthTokenKey],
        // Plan 4 Task 13: the SendGrid parent key (the same setting as the suppression sync's, ruling 1: one name for operators). The
        // provisioning service checks its other settings (SendGridIpsKey, EmailSharedParentDomainKey, AzureDns:*) per action.
        [ProviderKind.SendGrid] = [SendGridParentApiKeyKey],
    };

    /// <summary>
    /// Plan 4 Task 13 (spec 7.7): the parent account's sending IPs (a string array: <c>SendGrid:Ips:0</c>, <c>SendGrid:Ips:1</c>...) assigned to
    /// each dealer's subuser when it is created (dedicated IPs per dealer are deferred, U-P4-5). Configuration, never the repo.
    /// </summary>
    public const string SendGridIpsKey = "SendGrid:Ips";

    /// <summary>
    /// Plan 4 Task 13 (spec 7.8, U-P4-5): the platform-owned parent sending domain. Each dealer group gets <c>{tenantSlug}.{this}</c>,
    /// authenticated in SendGrid for its subuser, with the CNAMEs written to the Azure DNS zone. Key Vault or configuration, never the repo.
    /// </summary>
    public const string EmailSharedParentDomainKey = "Email:SharedParentDomain";

    /// <summary>The first missing <see cref="ProvisioningSettings"/> key of <paramref name="provider"/>, or null when all are set (names a key, never a value).</summary>
    public static string? MissingProvisioningSetting(IConfiguration configuration, ProviderKind provider)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return (ProvisioningSettings.GetValueOrDefault(provider) ?? []).FirstOrDefault(key => string.IsNullOrWhiteSpace(configuration[key]));
    }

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
        // Plan 4 Task 9: when set, the webhook origin must be usable (whether it is required is checked lazily, per provider).
        if (configuration[WebhooksPublicBaseUrlKey] is { Length: > 0 } baseUrl && !IsPublicBaseUrl(baseUrl))
            throw new InvalidOperationException($"Setting '{WebhooksPublicBaseUrlKey}' must be an absolute http(s) URL without a query or fragment.");
        ProviderWebhookRouteService.RetiredGrace(configuration);
    }

    /// <summary>
    /// Plan 4 Task 15 (startup, both hosts): <see cref="WebhooksPublicBaseUrlKey"/> stays optional here (it is required lazily, by the first send
    /// or webhook on a provider that needs it: <see cref="ValidatePlatform"/>), but when it is set it must be an absolute http(s) URL without a
    /// query, fragment or user info in every environment, and outside Development and Test it must also be https on a host that is not a loopback
    /// (Twilio signs, and SendGrid posts to, exactly this origin; a loopback or plain-http origin in a deployed host is a misconfiguration that
    /// would only show as refused callbacks). Development keeps any http(s) origin (a tunnel, http://localhost). Names the setting, never its value.
    /// </summary>
    /// <exception cref="InvalidOperationException">The setting is malformed, or not a public https origin outside Development and Test.</exception>
    public static void ValidatePublicBaseUrl(IConfiguration configuration, bool developmentOrTest)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration[WebhooksPublicBaseUrlKey] is not { } value || string.IsNullOrWhiteSpace(value))
            return;
        if (!IsPublicBaseUrl(value))
            throw new InvalidOperationException($"Setting '{WebhooksPublicBaseUrlKey}' must be an absolute http(s) URL without a query or fragment.");
        if (developmentOrTest)
            return;
        var url = new Uri(value.Trim(), UriKind.Absolute);
        if (url.Scheme != Uri.UriSchemeHttps || IsLoopback(url))
            throw new InvalidOperationException(
                $"Setting '{WebhooksPublicBaseUrlKey}' must be the API's public https origin outside Development and Test (not http, not localhost or a loopback address).");
    }

    private static bool IsLoopback(Uri url) =>
        url.IsLoopback || string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || url.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(url.Host.Trim('[', ']'), out var ip) && (System.Net.IPAddress.IsLoopback(ip) || ip.Equals(System.Net.IPAddress.Any) || ip.Equals(System.Net.IPAddress.IPv6Any)));

    /// <summary>
    /// Fix round 1 (M7): the one form of <see cref="WebhooksPublicBaseUrlKey"/> every user builds URLs from (status callbacks, signature
    /// verification): trimmed, without trailing slashes; null when unset.
    /// </summary>
    public static string? NormalizePublicBaseUrl(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().TrimEnd('/');

    /// <summary>An absolute http(s) URL with no query, fragment or user info.</summary>
    internal static bool IsPublicBaseUrl(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.UserInfo);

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
