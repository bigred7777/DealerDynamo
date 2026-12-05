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
/// so the account's personal data and the shared Data Protection key ring are protected exactly as the API expects; the KEK comes
/// from <c>Encryption__LocalKek</c> (the only provider so far, allowed in Development/Test or with <c>Security__AllowLocalKek=true</c>).
/// </summary>
public static class OperatorAccounts
{
    public sealed record Result(bool Succeeded, IReadOnlyList<string> Errors);

    /// <summary>
    /// Why the key-encryption key cannot be used in this environment (missing, malformed, or the local KEK in an environment that does
    /// not allow it), or null when it can. The CLI checks this before migrating (M8), so a refusal changes nothing. The message never
    /// includes the key.
    /// </summary>
    public static string? KeyProblem(Func<string, string?> getEnvironmentVariable)
    {
        try
        {
            using var kek = new LocalKeyEncryptionKeyProvider(Configuration(getEnvironmentVariable), new Environment(EnvironmentName(getEnvironmentVariable)));
            return null;
        }
        catch (InvalidOperationException e)
        {
            return e.Message;
        }
    }

    public static async Task<Result> CreateAsync(string connectionString, string email, string password,
        Func<string, string?> getEnvironmentVariable, CancellationToken ct = default)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Configuration(getEnvironmentVariable));
        services.AddSingleton<IHostEnvironment>(new Environment(EnvironmentName(getEnvironmentVariable)));
        services.AddSingleton<IKeyEncryptionKeyProvider, LocalKeyEncryptionKeyProvider>();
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
        var result = await users.CreateAsync(account, password);
        return new Result(result.Succeeded, result.Errors.Select(e => e.Description).ToList());
    }

    private static IConfiguration Configuration(Func<string, string?> getEnvironmentVariable) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [LocalKeyEncryptionKeyProvider.ConfigurationKey] = getEnvironmentVariable("Encryption__LocalKek"),
            [LocalKeyEncryptionKeyProvider.AllowLocalKekKey] = getEnvironmentVariable("Security__AllowLocalKek"),
        })
        .Build();

    private static string EnvironmentName(Func<string, string?> getEnvironmentVariable) =>
        getEnvironmentVariable("DOTNET_ENVIRONMENT") ?? getEnvironmentVariable("ASPNETCORE_ENVIRONMENT") ?? Environments.Production;

    private sealed class Environment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "DealerPlatform.Migrator";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
