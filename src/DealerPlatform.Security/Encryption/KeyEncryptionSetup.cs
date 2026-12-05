using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Security.Encryption;

/// <summary>Which KEK provider runs, and its Key Vault settings when that is the one.</summary>
public sealed record KeyEncryptionSettings(string Provider, AzureKeyVaultKekOptions? AzureKeyVault);

/// <summary>
/// Chooses and registers the <see cref="IKeyEncryptionKeyProvider"/> from configuration section <c>Security:Kek</c>.
/// <list type="bullet">
/// <item><c>Security:Kek:Provider</c>: <c>Local</c> or <c>AzureKeyVault</c> (case-insensitive). In Development and Test it
/// defaults to <c>Local</c>. Everywhere else it is required: nothing falls back to the local KEK silently.</item>
/// <item><c>Local</c> outside Development and Test also needs <c>Security:AllowLocalKek=true</c> (the allow-list from the final
/// review, FLAG 8). <c>Security:AllowLocalKek</c> never selects a provider by itself, and is ignored when the provider is
/// <c>AzureKeyVault</c>.</item>
/// <item><c>AzureKeyVault</c> needs <c>Security:Kek:AzureKeyVault:KeyId</c> (<c>https://{vault}.vault.azure.net/keys/{name}</c>,
/// optionally <c>/{version}</c> to pin one); <c>ManagedIdentityClientId</c> (a GUID) and <c>RefreshInterval</c> (1 minute to
/// 1 day, default 1 hour), <c>NetworkTimeout</c> (1 to 30 seconds, default 3) and <c>MaxRetries</c> (0 to 5, default 2) are
/// optional. Developer credentials are only tried in Development.</item>
/// </list>
/// Errors name the setting and its environment variable, never a configured value. No vault name, tenant id or secret belongs in
/// committed configuration.
/// </summary>
public static class KeyEncryptionSetup
{
    public const string ProviderKey = "Security:Kek:Provider";
    public const string KeyIdKey = "Security:Kek:AzureKeyVault:KeyId";
    public const string ManagedIdentityClientIdKey = "Security:Kek:AzureKeyVault:ManagedIdentityClientId";
    public const string RefreshIntervalKey = "Security:Kek:AzureKeyVault:RefreshInterval";
    public const string NetworkTimeoutKey = "Security:Kek:AzureKeyVault:NetworkTimeout";
    public const string MaxRetriesKey = "Security:Kek:AzureKeyVault:MaxRetries";
    public const string LocalProvider = "Local";
    public const string AzureKeyVaultProvider = "AzureKeyVault";
    public static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromHours(1);
    public static readonly TimeSpan DefaultNetworkTimeout = TimeSpan.FromSeconds(3);
    public const int DefaultMaxRetries = 2;
    private static readonly TimeSpan MinNetworkTimeout = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan MaxNetworkTimeout = TimeSpan.FromSeconds(30);
    private const int MaxMaxRetries = 5;
    private static readonly TimeSpan MinRefreshInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan MaxRefreshInterval = TimeSpan.FromDays(1);

    /// <summary>Every setting the KEK providers read (for hosts that build configuration from environment variables, like the migrator).</summary>
    public static IReadOnlyList<string> SettingNames { get; } =
    [
        ProviderKey, KeyIdKey, ManagedIdentityClientIdKey, RefreshIntervalKey, NetworkTimeoutKey, MaxRetriesKey,
        LocalKeyEncryptionKeyProvider.ConfigurationKey, LocalKeyEncryptionKeyProvider.AllowLocalKekKey,
    ];

    /// <summary>Developer credentials (Azure CLI, PowerShell, azd, Visual Studio, VS Code) are tried only in Development (R23).</summary>
    public static bool AllowDeveloperCredentials(IHostEnvironment environment) => environment.IsDevelopment();

    /// <summary>The environment variable for a setting (<c>A:B</c> → <c>A__B</c>).</summary>
    public static string EnvironmentVariable(string setting) => setting.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>Validates the provider settings (no network). The local key itself is validated when the local provider is created.</summary>
    /// <exception cref="InvalidOperationException">A setting is missing or invalid; the message names it, never its value.</exception>
    public static KeyEncryptionSettings Read(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        var developmentOrTest = environment.IsDevelopment() || environment.IsEnvironment("Test");
        var provider = configuration[ProviderKey]?.Trim();

        if (string.IsNullOrEmpty(provider))
        {
            if (developmentOrTest)
                return new KeyEncryptionSettings(LocalProvider, null);
            throw new InvalidOperationException(
                $"{Name(ProviderKey)} is required outside Development and Test to choose the key-encryption key: set it to '{AzureKeyVaultProvider}' "
                + $"(or to '{LocalProvider}' together with {Name(LocalKeyEncryptionKeyProvider.AllowLocalKekKey)} = true, which is not for real deployments).");
        }

        if (string.Equals(provider, LocalProvider, StringComparison.OrdinalIgnoreCase))
        {
            if (!developmentOrTest && !string.Equals(configuration[LocalKeyEncryptionKeyProvider.AllowLocalKekKey], "true", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"{Name(ProviderKey)} selects the local key-encryption key, which outside Development and Test also needs "
                    + $"{Name(LocalKeyEncryptionKeyProvider.AllowLocalKekKey)} set to true. Real deployments use '{AzureKeyVaultProvider}'.");
            return new KeyEncryptionSettings(LocalProvider, null);
        }

        if (!string.Equals(provider, AzureKeyVaultProvider, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{Name(ProviderKey)} must be '{LocalProvider}' or '{AzureKeyVaultProvider}'.");

        if (!KeyVaultKeyIdentifier.TryParse(configuration[KeyIdKey]?.Trim(), out var keyId))
            throw new InvalidOperationException(
                $"{Name(KeyIdKey)} is required with the '{AzureKeyVaultProvider}' provider: the key's URI, https://<vault>.vault.azure.net/keys/<name> "
                + "(add /<version> only to pin one version).");

        var clientId = configuration[ManagedIdentityClientIdKey]?.Trim();
        if (string.IsNullOrEmpty(clientId))
            clientId = null;
        else if (!Guid.TryParse(clientId, out _))
            throw new InvalidOperationException($"{Name(ManagedIdentityClientIdKey)} must be the client id (a GUID) of a user-assigned managed identity.");

        var refresh = DefaultRefreshInterval;
        var configuredRefresh = configuration[RefreshIntervalKey];
        if (!string.IsNullOrWhiteSpace(configuredRefresh)
            && (!TimeSpan.TryParse(configuredRefresh, CultureInfo.InvariantCulture, out refresh) || refresh < MinRefreshInterval || refresh > MaxRefreshInterval))
            throw new InvalidOperationException($"{Name(RefreshIntervalKey)} must be a time span from 00:01:00 to 1.00:00:00 (default 01:00:00).");

        var networkTimeout = DefaultNetworkTimeout;
        var configuredTimeout = configuration[NetworkTimeoutKey];
        if (!string.IsNullOrWhiteSpace(configuredTimeout)
            && (!TimeSpan.TryParse(configuredTimeout, CultureInfo.InvariantCulture, out networkTimeout) || networkTimeout < MinNetworkTimeout || networkTimeout > MaxNetworkTimeout))
            throw new InvalidOperationException($"{Name(NetworkTimeoutKey)} must be a time span from 00:00:01 to 00:00:30 (default 00:00:03).");

        var maxRetries = DefaultMaxRetries;
        var configuredRetries = configuration[MaxRetriesKey];
        if (!string.IsNullOrWhiteSpace(configuredRetries)
            && (!int.TryParse(configuredRetries, NumberStyles.None, CultureInfo.InvariantCulture, out maxRetries) || maxRetries > MaxMaxRetries))
            throw new InvalidOperationException($"{Name(MaxRetriesKey)} must be a whole number from 0 to {MaxMaxRetries} (default {DefaultMaxRetries}).");

        return new KeyEncryptionSettings(AzureKeyVaultProvider,
            new AzureKeyVaultKekOptions(keyId, clientId, refresh) { NetworkTimeout = networkTimeout, MaxRetries = maxRetries });
    }

    /// <summary>
    /// Registers <see cref="IKeyEncryptionKeyProvider"/> (singleton) as <see cref="Read"/> chooses, using the host's
    /// <see cref="IHostEnvironment"/>, <see cref="TimeProvider"/> and logging. For Key Vault it also registers the
    /// <see cref="AzureKeyVaultKeyClient"/> as <see cref="IKeyVaultKeyClient"/> unless one is registered (tests replace it).
    /// Nothing contacts Key Vault until the first wrap or unwrap.
    /// </summary>
    public static IServiceCollection AddKeyEncryption(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IKeyVaultKeyClient>(sp =>
        {
            var settings = Read(configuration, sp.GetRequiredService<IHostEnvironment>());
            var kv = settings.AzureKeyVault ?? throw new InvalidOperationException($"{Name(ProviderKey)} does not select '{AzureKeyVaultProvider}'.");
            return new AzureKeyVaultKeyClient(kv, AzureKeyVaultKeyClient.CreateCredential(kv, AllowDeveloperCredentials(sp.GetRequiredService<IHostEnvironment>())));
        });
        services.AddSingleton<IKeyEncryptionKeyProvider>(sp =>
        {
            var environment = sp.GetRequiredService<IHostEnvironment>();
            var settings = Read(configuration, environment);
            if (settings.AzureKeyVault is null)
                return new LocalKeyEncryptionKeyProvider(configuration, environment);
            return new AzureKeyVaultKeyEncryptionKeyProvider(settings.AzureKeyVault, sp.GetRequiredService<IKeyVaultKeyClient>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetService<ILogger<AzureKeyVaultKeyEncryptionKeyProvider>>());
        });
        return services;
    }

    /// <summary>
    /// Why the configured KEK cannot be used, or null when it can: the settings (<see cref="Read"/>), the local key, and for Key
    /// Vault a live round trip (resolve the current version, wrap and unwrap a throw-away key), which proves the credential, the
    /// role assignment and the key. Used by the migrator before it changes anything (M8). Never includes a configured value.
    /// </summary>
    public static string? Check(IConfiguration configuration, IHostEnvironment environment, IKeyVaultKeyClient? keyVaultClient = null)
    {
        try
        {
            var settings = Read(configuration, environment);
            if (settings.AzureKeyVault is not { } kv)
            {
                using var local = new LocalKeyEncryptionKeyProvider(configuration, environment);
                return null;
            }

            var client = keyVaultClient ?? new AzureKeyVaultKeyClient(kv, AzureKeyVaultKeyClient.CreateCredential(kv, AllowDeveloperCredentials(environment)));
            var provider = new AzureKeyVaultKeyEncryptionKeyProvider(kv, client);
            var probe = RandomNumberGenerator.GetBytes(32);
            var context = new DataKeyContext("kek-check", Guid.NewGuid().ToString("N"));
            var wrapped = provider.Wrap(probe, context);
            var unwrapped = provider.Unwrap(wrapped.KekId, wrapped.WrappedKey, context);
            var same = CryptographicOperations.FixedTimeEquals(probe, unwrapped);
            CryptographicOperations.ZeroMemory(probe);
            CryptographicOperations.ZeroMemory(unwrapped);
            return same ? null : "The key-encryption key in Azure Key Vault did not round-trip a test key.";
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
        catch (KeyEncryptionUnavailableException e)
        {
            return $"The key-encryption key in Azure Key Vault cannot be used: {e.Message} Check the network path, the identity and its 'Key Vault Crypto User' role on the key.";
        }
        catch (CryptographicException)
        {
            return "The key-encryption key in Azure Key Vault did not round-trip a test key.";
        }
    }

    private static string Name(string setting) => $"Setting '{setting}' (environment variable {EnvironmentVariable(setting)})";
}
