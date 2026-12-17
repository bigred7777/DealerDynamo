using Microsoft.Data.SqlClient;

namespace DealerPlatform.Testing;

/// <summary>
/// A database of its own on the fixture's server, dropped on dispose (people data encryption Task 6). Tests that run the whole migrator use
/// one: the shared test databases hold people that other tests left plain, half converted, colliding or deliberately broken, and a migrator run
/// converts and repairs every person it can see. A database can also be saved once (<see cref="BackupAsync"/>) and restored per test
/// (<see cref="RestoreAsync"/>), which is much quicker than migrating it again.
/// </summary>
public sealed class ScratchDatabase : IAsyncDisposable
{
    private readonly string _master;

    private ScratchDatabase(SqlServerFixture sql, string name)
    {
        Name = name;
        _master = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = "master" }.ConnectionString;
        ConnectionString = new SqlConnectionStringBuilder(sql.AdminConnectionString) { InitialCatalog = name }.ConnectionString;
    }

    public string Name { get; }

    /// <summary>The admin login on this database.</summary>
    public string ConnectionString { get; }

    /// <summary>A new, empty database.</summary>
    public static async Task<ScratchDatabase> CreateAsync(SqlServerFixture sql, string prefix)
    {
        var database = new ScratchDatabase(sql, NewName(prefix));
        await Db.ExecAsync(database._master, $"CREATE DATABASE [{database.Name}]");
        return database;
    }

    /// <summary>A new database restored from <paramref name="backupFile"/> (see <see cref="BackupAsync"/>).</summary>
    public static async Task<ScratchDatabase> RestoreAsync(SqlServerFixture sql, string prefix, string backupFile)
    {
        var database = new ScratchDatabase(sql, NewName(prefix));
        var files = await Db.QueryAsync(database._master, "RESTORE FILELISTONLY FROM DISK = @f", ("@f", backupFile));
        var directory = (string)(await Db.ScalarAsync(database._master, "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400))"))!;
        var moves = string.Join(", ", files.Select((f, i) =>
            $"MOVE N'{(string)f[0]!}' TO N'{directory.TrimEnd('/')}/{database.Name}_{i}{((string)f[2]! == "L" ? ".ldf" : ".mdf")}'"));
        await Db.ExecAsync(database._master, $"RESTORE DATABASE [{database.Name}] FROM DISK = @f WITH {moves}", ("@f", backupFile));
        return database;
    }

    /// <summary>Saves this database to a file on the server named after it and <paramref name="label"/> (overwritten) and returns its path.</summary>
    public async Task<string> BackupAsync(string label)
    {
        var directory = (string)(await Db.ScalarAsync(_master, "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))"))!;
        var file = $"{directory.TrimEnd('/')}/{Name}_{label}.bak";
        SqlConnection.ClearAllPools();
        await Db.ExecAsync(_master, $"BACKUP DATABASE [{Name}] TO DISK = @f WITH INIT, COPY_ONLY", ("@f", file));
        return file;
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
        await Db.ExecAsync(_master, $"IF DB_ID(N'{Name}') IS NOT NULL BEGIN ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{Name}]; END");
    }

    private static string NewName(string prefix) => $"DealerPlatform_{prefix}_{Guid.NewGuid().ToString("N")[..8]}";
}
