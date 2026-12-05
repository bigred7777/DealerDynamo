using DealerPlatform.Migrator;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace DealerPlatform.Data.Tests.Infrastructure;

/// <summary>One SQL Server container per test run, migrated once, shared by every test in the "sql" collection.</summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string DatabaseName = "DealerPlatform";

    private readonly MsSqlContainer _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest")
        .Build();

    public string AdminConnectionString { get; private set; } = "";

    /// <summary>Login dp_app_test is created in Task 4; until then this equals the admin connection string.</summary>
    public string AppConnectionString { get; private set; } = "";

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
        AppConnectionString = AdminConnectionString;

        await DatabaseMigrator.MigrateAsync(AdminConnectionString);
    }

    public async Task DisposeAsync() => await _container.DisposeAsync();
}

[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlServerFixture>;
