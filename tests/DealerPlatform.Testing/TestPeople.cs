using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Testing;

/// <summary>
/// People data encryption, Task 2: the test run's one key-encryption key and a people writer and directory over it, so people written here
/// are readable by the API host under test (which uses the same key through <c>IdentityTestHost.Kek</c>).
/// </summary>
public static class TestPeople
{
    /// <summary>Base64 32-byte test KEK, random per test run; nothing key-like is committed.</summary>
    public static string Kek { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static readonly ConditionalWeakTable<SqlServerFixture, Core> Cores = new();

    /// <summary>A writer over the run's KEK and contexts of <paramref name="sql"/>'s app login (one per fixture).</summary>
    public static PeopleWriter Writer(SqlServerFixture sql) => CoreOf(sql).Writer;

    /// <summary>A directory over the run's KEK (one per fixture: its per-context cache is per instance anyway).</summary>
    public static PeopleDirectory Directory(SqlServerFixture sql) => CoreOf(sql).Directory;

    /// <summary>A new, untracked person with every people column set (see <see cref="PeopleWriter.NewAsync"/>).</summary>
    public static Task<User> NewAsync(SqlServerFixture sql, Guid tenantId, string email, string displayName, UserStatus status = UserStatus.Invited) =>
        Writer(sql).NewAsync(tenantId, email, displayName, status, CancellationToken.None);

    /// <summary>Adds a new converted person to the dealership (app login, as the dealership) and returns its id.</summary>
    public static async Task<Guid> AddAsync(SqlServerFixture sql, Guid tenantId, string email, string displayName, UserStatus status = UserStatus.Invited)
    {
        var user = await NewAsync(sql, tenantId, email, displayName, status);
        await using var db = TenantScope.Create(sql, tenantId);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>The local key-encryption key provider over <see cref="Kek"/> (Test environment).</summary>
    public static LocalKeyEncryptionKeyProvider KekProvider() =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [LocalKeyEncryptionKeyProvider.ConfigurationKey] = Kek }).Build(),
            new TestEnvironment());

    private static Core CoreOf(SqlServerFixture sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return Cores.GetValue(sql, f => new Core(f));
    }

    private sealed class Core
    {
        public Core(SqlServerFixture sql)
        {
            var kek = KekProvider();
            var encryptor = new AesGcmFieldEncryptor(new DataKeyStore(t => TenantScope.Create(sql, t), kek));
            var fingerprints = new PeopleFingerprints(t => TenantScope.Create(sql, t), kek);
            Directory = new PeopleDirectory(encryptor, fingerprints, NullLogger<PeopleDirectory>.Instance);
            Writer = new PeopleWriter(encryptor, fingerprints, Directory);
        }

        public PeopleDirectory Directory { get; }
        public PeopleWriter Writer { get; }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
