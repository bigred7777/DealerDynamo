using DealerPlatform.Migrator;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace DealerPlatform.Testing;

/// <summary>One SQL Server container per test run, migrated once (PlatformDbContext then AccountsDbContext), shared by every test in the "sql" collection.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string DatabaseName = "DealerPlatform";

    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .WithCreateParameterModifier(ContainerResources.Apply)
        .Build();

    public string ContainerId => _container.Id;

    public string AdminConnectionString { get; private set; } = "";

    /// <summary>Login dp_app_test, member of dp_app: least privilege and subject to RLS.</summary>
    public string AppConnectionString { get; private set; } = "";

    /// <summary>Login dp_relay_test, member of dp_relay.</summary>
    public string RelayConnectionString { get; private set; } = "";

    /// <summary>Login dp_platform_test, member of dp_platform.</summary>
    public string PlatformConnectionString { get; private set; } = "";

    /// <summary>Login dp_identity_test, member of dp_identity: the account store (schema identity only).</summary>
    public string IdentityConnectionString { get; private set; } = "";

    /// <summary>Login dp_scheduler_test, member of dp_scheduler: EXECUTE on the job claim/complete/fail procedures only.</summary>
    public string SchedulerConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        try
        {
            await CreateAndMigrateAsync();
        }
        catch
        {
            await _container.DisposeAsync(); // don't leak the container if init fails
            throw;
        }
    }

    private async Task CreateAndMigrateAsync()
    {
        var master = new SqlConnectionStringBuilder(_container.GetConnectionString());
        await using (var conn = new SqlConnection(master.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"CREATE DATABASE [{DatabaseName}]", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        master.InitialCatalog = DatabaseName;
        AdminConnectionString = master.ConnectionString;

        await DatabaseMigrator.MigrateAsync(AdminConnectionString);

        AppConnectionString = await CreateLoginAsync("dp_app_test", "dp_app");
        RelayConnectionString = await CreateLoginAsync("dp_relay_test", "dp_relay");
        PlatformConnectionString = await CreateLoginAsync("dp_platform_test", "dp_platform");
        IdentityConnectionString = await CreateLoginAsync("dp_identity_test", "dp_identity");
        SchedulerConnectionString = await CreateLoginAsync("dp_scheduler_test", "dp_scheduler");
    }

    /// <summary>Creates a SQL login with a random strong password, maps it to a database user in <paramref name="role"/>.</summary>
    private async Task<string> CreateLoginAsync(string login, string role)
    {
        // Letters, digits and symbols from every class; no quotes, so it is safe to inline in CREATE LOGIN.
        var password = "Dp1!" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24))
            .Replace('+', 'x').Replace('/', 'y').Replace('=', 'z');
        await using (var conn = new SqlConnection(AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand($"""
                CREATE LOGIN [{login}] WITH PASSWORD = N'{password}', CHECK_POLICY = ON, DEFAULT_DATABASE = [{DatabaseName}];
                CREATE USER [{login}] FOR LOGIN [{login}];
                ALTER ROLE [{role}] ADD MEMBER [{login}];
                """, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        return new SqlConnectionStringBuilder(AdminConnectionString) { UserID = login, Password = password }.ConnectionString;
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
