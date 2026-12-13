using System.Net;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Webhooks;
using DealerPlatform.Caching;
using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Security.Encryption;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Settings whose built-in defaults only make sense on a developer machine (M1). Outside the Development and Test environments the
/// API refuses to start, with a message naming the setting (never its value), when <c>Redis:ConnectionString</c> is not set,
/// <c>Redis:Environment</c> is missing or <c>dev</c>, or an account link (<c>Account:PasswordResetUrl</c>, <c>Account:InviteUrl</c>)
/// is not an absolute https URL on a real host (the committed defaults point at https://localhost), or the inbound webhook signing key
/// (<c>Crm:Webhooks:SigningKey</c>) is not set; in every environment a signing key (or <c>Crm:Webhooks:PreviousSigningKey</c>) that is set must be at least 32 bytes. The unsubscribe link
/// settings (<c>Crm:Unsubscribe:*</c>) are checked by <see cref="UnsubscribeOptions.Validate"/>; Plan 4 Task 15: <c>Webhooks:PublicBaseUrl</c>,
/// when set, by <see cref="MessagingProviders.ValidatePublicBaseUrl"/> (https and not a loopback outside Development and Test). The connection strings are
/// checked in every environment by <see cref="ApiConnectionStrings"/>. User management Task 1: the account email settings
/// (<c>Account:Email:*</c>), when the provider is set, by <see cref="AccountEmailOptions.From"/> in every environment. The key-encryption key settings (<c>Security:Kek:*</c>, see
/// <see cref="KeyEncryptionSetup"/>) are checked in every environment, last: outside Development and Test a provider must be chosen.
/// </summary>
public static class StartupValidation
{
    /// <summary>The environment name integration tests may use besides Development.</summary>
    public const string TestEnvironment = "Test";

    /// <exception cref="InvalidOperationException">A setting is missing or still a development default.</exception>
    public static void Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!IsDevelopmentOrTest(environment))
        {
            var redis = configuration.GetSection(RedisOptions.SectionName);
            RedisOptions.RequireExplicit(redis[nameof(RedisOptions.ConnectionString)], redis[nameof(RedisOptions.Environment)]);
            RequirePublicHttpsUrl(configuration, nameof(AccountLinkOptions.PasswordResetUrl));
            RequirePublicHttpsUrl(configuration, nameof(AccountLinkOptions.InviteUrl));
            if (string.IsNullOrEmpty(configuration[WebhookOptions.SigningKeyKey]))
                throw new InvalidOperationException(
                    $"Setting '{WebhookOptions.SigningKeyKey}' is required outside Development (environment variable Crm__Webhooks__SigningKey or user secrets).");
        }

        // Wherever it is set, a short webhook signing key refuses to start (the message never carries the value).
        foreach (var name in new[] { WebhookOptions.SigningKeyKey, WebhookOptions.PreviousSigningKeyKey })
        {
            if (!string.IsNullOrEmpty(configuration[name]) && !WebhookSignature.IsUsableKey(configuration[name]))
                throw new InvalidOperationException($"Setting '{name}' must be at least {WebhookSignature.MinKeyBytes} bytes.");
        }

        // Task 16 (R6): the unsubscribe token key (required outside Development/Test; at least 32 bytes wherever set) and the public base URL.
        UnsubscribeOptions.Validate(configuration, IsDevelopmentOrTest(environment));

        // Plan 4 Task 15: the provider webhook origin (Twilio signs exactly this URL), when set; required lazily by the first Twilio webhook or send.
        MessagingProviders.ValidatePublicBaseUrl(configuration, IsDevelopmentOrTest(environment));

        // Plan 7 Task 11: the development mail folder is refused outside Development (every other environment, Test included).
        DevelopmentMailFolder.Validate(configuration, environment);

        // User management Task 1 (U16): the account email settings, wherever the provider is set. Whether a sender exists at all is checked on
        // the built host (AccountEmailSetup.EnsureSender), so test hosts can register a double.
        AccountEmailOptions.From(configuration);

        // Settings only, no network: Key Vault is first contacted on the first wrap or unwrap.
        KeyEncryptionSetup.Read(configuration, environment);
    }

    /// <summary>Development, or the <see cref="TestEnvironment"/> environment.</summary>
    public static bool IsDevelopmentOrTest(IHostEnvironment environment) =>
        environment.IsDevelopment() || environment.IsEnvironment(TestEnvironment);

    private static void RequirePublicHttpsUrl(IConfiguration configuration, string name)
    {
        var key = $"{AccountLinkOptions.SectionName}:{name}";
        var value = configuration[key];
        if (!Uri.TryCreate(value, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps || IsLoopback(url))
            throw new InvalidOperationException(
                $"Setting '{key}' must be the SPA's absolute https URL outside Development (the default points at localhost).");
    }

    private static bool IsLoopback(Uri url) =>
        url.IsLoopback || string.Equals(url.Host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(url.Host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
}
