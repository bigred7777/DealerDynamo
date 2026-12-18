using DealerPlatform.Data;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Migrator;

/// <summary>
/// People data encryption, Task 3: the people core for the migrator (the dev seed now; the backfill in Task 6). The key-encryption key is
/// chosen from environment variables exactly as <see cref="OperatorAccounts"/> chooses it (and as the API does), so the people it writes are
/// readable by the API that uses the same key. Every context is a new one on the admin connection string, bound to the dealership it is
/// asked for (row-level security applies to the admin login too). Check <see cref="OperatorAccounts.KeyProblem"/> and
/// <see cref="PeopleSetup.UnicodeNormalizationProblem"/> before creating one: <see cref="Create"/> does not contact the key store.
/// Disposing zeroes the cached keys.
/// </summary>
public sealed class MigratorPeople : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    private MigratorPeople(ServiceProvider services)
    {
        _services = services;
        Writer = services.GetRequiredService<PeopleWriter>();
        Directory = services.GetRequiredService<PeopleDirectory>();
        Fingerprints = services.GetRequiredService<PeopleFingerprints>();
        Encryptor = services.GetRequiredService<IFieldEncryptor>();
        DataKeys = services.GetRequiredService<DataKeyStore>();
    }

    public PeopleWriter Writer { get; }

    public PeopleDirectory Directory { get; }

    public PeopleFingerprints Fingerprints { get; }

    public IFieldEncryptor Encryptor { get; }

    /// <summary>The data key store under <see cref="Encryptor"/> (Task 6: the backfill's pre-flight unwraps each dealership's active key).</summary>
    public DataKeyStore DataKeys { get; }

    /// <exception cref="InvalidOperationException">The key-encryption key settings are not usable, or Unicode normalisation does not compose
    /// in this runtime (no ICU). The messages name settings only, never a value.</exception>
    public static MigratorPeople Create(string adminConnectionString, Func<string, string?> getEnvironmentVariable) =>
        Create(adminConnectionString, getEnvironmentVariable, null);

    /// <inheritdoc cref="Create(string, Func{string, string?})"/>
    /// <param name="wrapKek">Replaces the key-encryption key provider with one that wraps it (tests: a key vault that goes away mid-run).</param>
    internal static MigratorPeople Create(string adminConnectionString, Func<string, string?> getEnvironmentVariable,
        Func<IKeyEncryptionKeyProvider, IKeyEncryptionKeyProvider>? wrapKek)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(adminConnectionString);
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        var configuration = OperatorAccounts.Configuration(getEnvironmentVariable);
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(adminConnectionString).Options;

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(configuration);
        services.AddSingleton<IHostEnvironment>(new OperatorAccounts.Environment(OperatorAccounts.EnvironmentName(getEnvironmentVariable)));
        services.AddKeyEncryption(configuration);
        if (wrapKek is not null)
        {
            var registered = services.Last(d => d.ServiceType == typeof(IKeyEncryptionKeyProvider));
            services.Remove(registered);
            services.AddSingleton(sp => wrapKek(Resolve(sp, registered)));
        }

        services.AddSingleton<Func<Guid, PlatformDbContext>>(_ => tenantId => new PlatformDbContext(options, new Dealership(tenantId)));
        services.AddSingleton(sp => new DataKeyStore(
            sp.GetRequiredService<Func<Guid, PlatformDbContext>>(), sp.GetRequiredService<IKeyEncryptionKeyProvider>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IFieldEncryptor>(sp => new AesGcmFieldEncryptor(sp.GetRequiredService<DataKeyStore>()));
        services.AddPeopleDirectory();

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        try
        {
            provider.GetRequiredService<IKeyEncryptionKeyProvider>(); // settings problems surface here, before anything is written
            return new MigratorPeople(provider);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    private static IKeyEncryptionKeyProvider Resolve(IServiceProvider sp, ServiceDescriptor registered) =>
        (IKeyEncryptionKeyProvider)(registered.ImplementationInstance
            ?? registered.ImplementationFactory?.Invoke(sp)
            ?? ActivatorUtilities.CreateInstance(sp, registered.ImplementationType!));

    private sealed record Dealership(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
