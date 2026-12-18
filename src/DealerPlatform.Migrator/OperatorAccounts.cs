using DealerPlatform.Identity;
using DealerPlatform.Security.Encryption;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Migrator;

/// <summary>
/// Creates platform-operator accounts (<see cref="IdentityAccount.IsPlatformOperator"/>, no <c>platform.User</c> link). Only this
/// CLI creates them, never the API. Uses the same account-store registration as the API (<see cref="IdentitySetup.AddAccountStore"/>),
/// so the account's personal data and the shared Data Protection key ring are protected exactly as the API expects. The KEK is
/// chosen exactly as in the API (<see cref="KeyEncryptionSetup"/>), from environment variables: <c>Security__Kek__Provider</c>
/// (<c>AzureKeyVault</c> with <c>Security__Kek__AzureKeyVault__KeyId</c> and optionally <c>..__ManagedIdentityClientId</c>, or
/// <c>Local</c> with <c>Encryption__LocalKek</c>, which outside Development/Test also needs <c>Security__AllowLocalKek=true</c>).
/// </summary>
public static class OperatorAccounts
{
    public sealed record Result(bool Succeeded, IReadOnlyList<string> Errors);

    /// <summary>
    /// Why the key-encryption key cannot be used in this environment, or null when it can: no provider chosen outside
    /// Development/Test, a missing or malformed setting, the local KEK where it is not allowed, or (Key Vault) a failed live round
    /// trip: unreachable, no permission, no such key (<see cref="KeyEncryptionSetup.Check"/>). The CLI checks this before migrating
    /// (M8), so a refusal changes nothing. The message never includes a configured value. <paramref name="keyVaultClient"/> replaces
    /// the Azure client (tests).
    /// </summary>
    public static string? KeyProblem(Func<string, string?> getEnvironmentVariable, IKeyVaultKeyClient? keyVaultClient = null) =>
        KeyEncryptionSetup.Check(Configuration(getEnvironmentVariable), new Environment(EnvironmentName(getEnvironmentVariable)), keyVaultClient);

    public static async Task<Result> CreateAsync(string connectionString, string email, string password,
        Func<string, string?> getEnvironmentVariable, CancellationToken ct = default)
    {
        var configuration = Configuration(getEnvironmentVariable);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddSingleton<IHostEnvironment>(new Environment(EnvironmentName(getEnvironmentVariable)));
        services.AddKeyEncryption(configuration);
        services.AddAccountStore(connectionString);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        try
        {
            provider.GetRequiredService<IKeyEncryptionKeyProvider>();
        }
        catch (InvalidOperationException e)
        {
            return new Result(false, [e.Message]); // never the key: the provider's messages name settings only
        }
        await using var scope = provider.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var account = new IdentityAccount
        {
            UserName = email,
            Email = email,
            // Nobody else can confirm an operator's address; the person running the migrator vouches for it.
            EmailConfirmed = true,
            IsPlatformOperator = true,
            CreatedAt = DateTime.UtcNow,
        };
        IdentityResult result;
        try
        {
            result = await users.CreateAsync(account, password);
        }
        catch (Exception e) when (Unavailable(e) is { } unavailable)
        {
            // Key Vault became unreachable after the check (Data Protection may wrap it): report it like the check would (no
            // values), not as a crash.
            return new Result(false, [$"The key-encryption key cannot be used right now: {unavailable.Message}"]);
        }

        // Final review: the descriptions of these four quote the address; their codes say the same without it.
        return new Result(result.Succeeded, result.Errors
            .Select(e => e.Code is "DuplicateUserName" or "DuplicateEmail" or "InvalidUserName" or "InvalidEmail" ? $"{e.Code}." : e.Description)
            .ToList());
    }

    private static KeyEncryptionUnavailableException? Unavailable(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is KeyEncryptionUnavailableException unavailable)
                return unavailable;
        return null;
    }

    /// <summary>The KEK settings (and nothing else) from their environment variables, e.g. <c>Security__Kek__Provider</c>.</summary>
    internal static IConfiguration Configuration(Func<string, string?> getEnvironmentVariable) => new ConfigurationBuilder()
        .AddInMemoryCollection(KeyEncryptionSetup.SettingNames.ToDictionary(name => name, name => getEnvironmentVariable(KeyEncryptionSetup.EnvironmentVariable(name))))
        .Build();

    internal static string EnvironmentName(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable("DOTNET_ENVIRONMENT") ?? getEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environments.Production;

    internal sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "DealerPlatform.Migrator";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
