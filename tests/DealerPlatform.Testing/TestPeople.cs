using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Migrator;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Security.People;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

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

    /// <summary>
    /// A new, untracked person with every people column set (see <see cref="PeopleWriter.NewAsync"/>); with <paramref name="id"/>, that id
    /// (the values are bound to it). The caller adds and saves it.
    /// </summary>
    public static async Task<User> NewAsync(
        SqlServerFixture sql, Guid tenantId, string email, string displayName, UserStatus status = UserStatus.Invited, Guid? id = null)
    {
        if (id is not { } userId)
            return await Writer(sql).NewAsync(tenantId, email, displayName, status, CancellationToken.None);
        var encrypted = await Writer(sql).EncryptAsync(tenantId, userId, email, displayName, CancellationToken.None);
        return PeopleWriter.Build(tenantId, userId, email, displayName, status, encrypted);
    }

    /// <summary>The run's people core over <paramref name="sql"/>'s app login: fingerprints (one per fixture).</summary>
    public static PeopleFingerprints Fingerprints(SqlServerFixture sql) => CoreOf(sql).Fingerprints;

    /// <summary>The run's field encryptor over <paramref name="sql"/>'s app login (one per fixture).</summary>
    public static IFieldEncryptor Encryptor(SqlServerFixture sql) => CoreOf(sql).Encryptor;

    /// <summary>Adds a new converted person to the dealership (app login, as the dealership) and returns its id.</summary>
    public static async Task<Guid> AddAsync(SqlServerFixture sql, Guid tenantId, string email, string displayName, UserStatus status = UserStatus.Invited)
    {
        var user = await NewAsync(sql, tenantId, email, displayName, status);
        await using var db = TenantScope.Create(sql, tenantId);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>A key id no dealership has: a person whose <c>EncryptionKeyId</c> is set to it does not decrypt.</summary>
    public const string UnknownKeyId = "dek-20261214000000-00000000";

    /// <summary>
    /// Adds a person written only in the plain columns (not converted yet, as before the backfill) and returns its id. Hand-built on purpose:
    /// a plain-only row is what this helper makes.
    /// </summary>
    public static async Task<Guid> AddPlainAsync(SqlServerFixture sql, Guid tenantId, string email, string displayName, UserStatus status = UserStatus.Invited)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var user = new User { Id = PeopleWriter.NewId(), TenantId = tenantId, Email = email, DisplayName = displayName, Status = status };
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>The plain name of a converted person drifts from its encrypted one (as a write by an older build would leave it).</summary>
    public static Task DriftPlainNameAsync(SqlServerFixture sql, Guid tenantId, Guid userId, string plain) =>
        ExecAsync(sql, tenantId, "UPDATE platform.[User] SET DisplayName = @n WHERE Id = @id", ("@n", plain), ("@id", userId));

    /// <summary>Makes a converted person unreadable: their key id becomes one the dealership does not have.</summary>
    public static Task BreakAsync(SqlServerFixture sql, Guid tenantId, Guid userId) =>
        ExecAsync(sql, tenantId, "UPDATE platform.[User] SET EncryptionKeyId = @k WHERE Id = @id", ("@k", UnknownKeyId), ("@id", userId));

    /// <summary>
    /// Rotates the dealership's data key and stores the person again under the new key (address and name unchanged), so a host that has
    /// cached the old key needs the key-encryption key to read them.
    /// </summary>
    public static async Task ReencryptUnderAFreshKeyAsync(SqlServerFixture sql, Guid tenantId, Guid userId, string email, string name)
    {
        using var store = new DataKeyStore(t => TenantScope.Create(sql, t), KekProvider());
        await store.RotateAsync(tenantId, default);
        var batch = await new AesGcmFieldEncryptor(store).EncryptManyAsync(tenantId, userId,
            [new FieldPlaintext(Purposes.PersonEmail, email), new FieldPlaintext(Purposes.PersonDisplayName, name)], default);
        await ExecAsync(sql, tenantId, "UPDATE platform.[User] SET EmailEncrypted = @e, DisplayNameEncrypted = @n, EncryptionKeyId = @k WHERE Id = @id",
            ("@e", batch.Ciphertexts[0]), ("@n", batch.Ciphertexts[1]), ("@k", batch.KeyId), ("@id", userId));
    }

    private static async Task ExecAsync(SqlServerFixture sql, Guid tenantId, string text, params (string, object)[] args)
    {
        // As the admin login with the dealership in SESSION_CONTEXT (row-level security).
        await using var conn = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        Assert.Equal(1, await Db.ExecAsync(conn, text, args));
    }

    /// <summary>
    /// The environment variables a migrator run needs to write people readable by the hosts under test: the local key-encryption key
    /// (<see cref="Kek"/>) in the Test environment, plus <paramref name="extra"/>.
    /// </summary>
    public static Func<string, string?> MigratorEnvironment(params (string Name, string? Value)[] extra)
    {
        var variables = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["DOTNET_ENVIRONMENT"] = "Test",
            ["Security__Kek__Provider"] = "Local",
            ["Encryption__LocalKek"] = Kek,
        };
        foreach (var (name, value) in extra)
            variables[name] = value;
        return name => variables.GetValueOrDefault(name);
    }

    /// <summary>The migrator's people core over <see cref="MigratorEnvironment"/> and <paramref name="sql"/>'s admin login (dispose it).</summary>
    public static MigratorPeople Migrator(SqlServerFixture sql) => MigratorPeople.Create(sql.AdminConnectionString, MigratorEnvironment());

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
            Encryptor = new AesGcmFieldEncryptor(new DataKeyStore(t => TenantScope.Create(sql, t), kek));
            Fingerprints = new PeopleFingerprints(t => TenantScope.Create(sql, t), kek);
            Directory = new PeopleDirectory(Encryptor, Fingerprints, NullLogger<PeopleDirectory>.Instance);
            Writer = new PeopleWriter(Encryptor, Fingerprints, Directory);
        }

        public IFieldEncryptor Encryptor { get; }
        public PeopleFingerprints Fingerprints { get; }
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
