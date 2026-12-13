using System.Net.Mail;
using DealerPlatform.Crm;
using DealerPlatform.Crm.Messaging.SendGrid;
using DealerPlatform.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DealerPlatform.Api.Auth;

/// <summary>
/// User management Task 1 (spec U16): the platform's own email account for account emails (invitations, password resets), section
/// <c>Account:Email</c>. Nothing is chosen until <see cref="ProviderKey"/> is set; then:
/// <list type="bullet">
/// <item><see cref="ProviderKey"/>: <c>SendGrid</c> (case-insensitive), the only provider.</item>
/// <item><see cref="FromAddressKey"/>: required; a plain address (no display name) on a domain the SendGrid account has authenticated.</item>
/// <item><see cref="FromNameKey"/>: optional display name, default <see cref="DefaultFromName"/>; at most 200 characters, no control characters.</item>
/// <item><see cref="ApiKeyKey"/>: required, <b>secret</b>: a SendGrid API key with the Mail Send permission only, from Key Vault or the
/// environment (<c>Account__Email__ApiKey</c>), like the other platform secrets; never in a file of the repository.</item>
/// <item><see cref="RegionKey"/>: optional, <c>Global</c> (default) or <c>Eu</c>, the API region of the account.</item>
/// </list>
/// A bad value refuses to start in every environment with a message naming the setting, never its value. <see cref="ToString"/> prints
/// the region only.
/// </summary>
public sealed class AccountEmailOptions
{
    public const string SectionName = "Account:Email";
    public const string ProviderKey = SectionName + ":Provider";
    public const string FromAddressKey = SectionName + ":FromAddress";
    public const string FromNameKey = SectionName + ":FromName";
    public const string ApiKeyKey = SectionName + ":ApiKey";
    public const string RegionKey = SectionName + ":Region";

    public const string SendGridProvider = "SendGrid";
    public const string DefaultFromName = AccountEmailText.Product;
    public const int MaxAddressLength = 320;
    public const int MaxFromNameLength = 200;

    private AccountEmailOptions(SendGridRegion region, string fromAddress, string fromName, string apiKey)
    {
        Region = region;
        FromAddress = fromAddress;
        FromName = fromName;
        ApiKey = apiKey;
    }

    public SendGridRegion Region { get; }
    public string FromAddress { get; }
    public string FromName { get; }

    /// <summary>The secret key: goes nowhere but the Authorization header.</summary>
    internal string ApiKey { get; }

    public override string ToString() => $"AccountEmailOptions {{ Region = {Region} }}";

    /// <summary>The settings, or null when <see cref="ProviderKey"/> is not set (no account email provider is configured).</summary>
    /// <exception cref="InvalidOperationException">A setting is missing or malformed (the message names it, never its value).</exception>
    public static AccountEmailOptions? From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var provider = configuration[ProviderKey];
        if (string.IsNullOrWhiteSpace(provider))
            return null;
        if (!string.Equals(provider.Trim(), SendGridProvider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Setting '{ProviderKey}' names an unknown provider. Known providers: {SendGridProvider} (or leave the setting unset).");

        var fromAddress = configuration[FromAddressKey]?.Trim();
        if (string.IsNullOrEmpty(fromAddress) || fromAddress.Length > MaxAddressLength
            || !MailAddress.TryCreate(fromAddress, out var parsed) || !string.Equals(parsed.Address, fromAddress, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"Setting '{FromAddressKey}' must be a plain email address (no display name) when '{ProviderKey}' is set.");

        var fromName = configuration[FromNameKey]?.Trim();
        if (string.IsNullOrEmpty(fromName))
            fromName = DefaultFromName;
        else if (fromName.Length > MaxFromNameLength || fromName.Any(char.IsControl))
            throw new InvalidOperationException(
                $"Setting '{FromNameKey}' must be at most {MaxFromNameLength} characters without line breaks or control characters.");

        var apiKey = configuration[ApiKeyKey]?.Trim();
        if (string.IsNullOrEmpty(apiKey))
            throw new InvalidOperationException(
                $"Setting '{ApiKeyKey}' is required when '{ProviderKey}' is set (a key with the Mail Send permission, from Key Vault or environment variable Account__Email__ApiKey).");
        if (apiKey.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            throw new InvalidOperationException($"Setting '{ApiKeyKey}' must be a single API key without spaces.");

        var region = SendGridRegion.Global;
        if (configuration[RegionKey] is { } rawRegion && !string.IsNullOrWhiteSpace(rawRegion))
        {
            var match = Enum.GetNames<SendGridRegion>().FirstOrDefault(n => string.Equals(n, rawRegion.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
                throw new InvalidOperationException(
                    $"Setting '{RegionKey}' must be one of: {string.Join(", ", Enum.GetNames<SendGridRegion>())} (or leave it unset for Global).");
            region = Enum.Parse<SendGridRegion>(match);
        }

        return new AccountEmailOptions(region, fromAddress, fromName, apiKey);
    }
}

/// <summary>Registration of the account email sender and the start-up check (spec U16).</summary>
public static class AccountEmailSetup
{
    /// <summary>
    /// With <see cref="AccountEmailOptions"/> configured, replaces the logging default (<see cref="LoggingAccountEmailSender"/>, registered by
    /// <c>AddAccountStore</c>) with <see cref="SendGridAccountEmailSender"/>, on the CRM's SendGrid send client (10 s, never retried, no request
    /// logging, no redirects). Without them, changes nothing. Call after <c>AddPlatformAuth</c> and before <c>AddDevelopmentMailFolder</c>, so
    /// in Development the mail folder still wins.
    /// </summary>
    /// <exception cref="InvalidOperationException">A setting is malformed (see <see cref="AccountEmailOptions.From"/>).</exception>
    public static IServiceCollection AddAccountEmail(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (AccountEmailOptions.From(configuration) is not { } options)
            return services;
        services.AddSingleton(options);
        // The named SendGrid clients and SendGridClient (registering them again, as AddCrm does too, configures the same values).
        services.AddProviderHttpClients();
        services.Replace(ServiceDescriptor.Singleton<IAccountEmailSender, SendGridAccountEmailSender>());
        return services;
    }

    /// <summary>
    /// Fix round 1: the queue and hosted service that send account emails outside the request (forgot-password), so the answer never waits on
    /// the provider. The sender is whichever <see cref="IAccountEmailSender"/> the host ends up with.
    /// </summary>
    public static IServiceCollection AddAccountEmailQueue(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(sp => new AccountEmailQueue(sp.GetRequiredService<ILogger<AccountEmailQueue>>()));
        services.AddHostedService(sp => new AccountEmailQueueWorker(
            sp.GetRequiredService<AccountEmailQueue>(), sp.GetRequiredService<IAccountEmailSender>(), sp.GetRequiredService<ILogger<AccountEmailQueueWorker>>()));
        return services;
    }

    public const string NoSenderMessage =
        "No sender for account emails (invitations, password resets) outside Development: set 'Account:Email:Provider' to 'SendGrid' "
        + "with 'Account:Email:FromAddress' and 'Account:Email:ApiKey' (Key Vault or environment).";

    /// <summary>
    /// Outside Development, refuses to start when the account email sender is still the logging default: invitations and password resets
    /// would go nowhere. Any other sender passes (the configured one, or a test host's double). Run on the built host.
    /// </summary>
    /// <exception cref="InvalidOperationException">No sender outside Development.</exception>
    public static void EnsureSender(IServiceProvider services, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        if (!environment.IsDevelopment() && services.GetRequiredService<IAccountEmailSender>() is LoggingAccountEmailSender)
            throw new InvalidOperationException(NoSenderMessage);
    }
}
