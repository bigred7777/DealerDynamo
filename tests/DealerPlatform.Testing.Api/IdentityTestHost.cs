using DealerPlatform.Data;
using DealerPlatform.Identity;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// Builds the account store the way the API host does (<see cref="IdentitySetup.AddAccountStore"/> on the dp_identity login),
/// with the local key-encryption key. One KEK per test run: the Data Protection key ring in the shared database is encrypted
/// with it, so every provider (and the migrator CLI under test) must use the same one.
/// </summary>
public static class IdentityTestHost
{
    /// <summary>
    /// Base64 32-byte KEK, random per test run; nothing key-like is committed. The same key as <see cref="TestPeople.Kek"/>, so people
    /// written by <see cref="TestPeople"/> are readable by the API under test.
    /// </summary>
    public static string Kek => TestPeople.Kek;

    public const string EnvironmentName = "Development";

    /// <param name="accountStore">The account store's connection string (default: the fixture's dp_identity login), e.g. a database of a
    /// test's own that the migrator built.</param>
    public static ServiceProvider Build(SqlServerFixture sql, IAccountEmailSender? email = null, Action<IServiceCollection>? configure = null,
        string? accountStore = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [LocalKeyEncryptionKeyProvider.ConfigurationKey] = Kek })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new Env());
        services.AddSingleton<IKeyEncryptionKeyProvider, LocalKeyEncryptionKeyProvider>();
        // What the API registers for InviteService (people data encryption Task 3): dealership contexts on the app login and the people core.
        services.AddSingleton<Func<Guid, PlatformDbContext>>(_ => tenantId => TenantScope.Create(sql, tenantId));
        services.AddSingleton(sp => new DataKeyStore(sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>()));
        services.AddSingleton<IFieldEncryptor>(sp => new AesGcmFieldEncryptor(sp.GetRequiredService<DataKeyStore>()));
        services.AddPeopleDirectory();
        services.AddSingleton<IAccountEmailSender>(email ?? new CapturingAccountEmailSender());
        services.AddAccountStore(accountStore ?? sql.IdentityConnectionString).AddSignInManager();
        services.AddAuthentication();
        configure?.Invoke(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = IdentityTestHost.EnvironmentName;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
