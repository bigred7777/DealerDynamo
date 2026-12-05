namespace DealerPlatform.Migrator;

/// <summary>Command line: <c>DealerPlatform.Migrator &lt;admin-connection-string&gt; [--seed-dev]</c>.</summary>
public static class MigratorCli
{
    /// <summary>Must be exactly "1" for <c>--seed-dev</c> to run: dev data must never be written to a real environment by accident.</summary>
    public const string AllowDevSeedVariable = "DEALERPLATFORM_ALLOW_DEV_SEED";

    public const string ConnectionVariable = "DEALERPLATFORM_ADMIN_CONNECTION";

    /// <summary>Returns the process exit code: 0 success, 1 usage error, 2 <c>--seed-dev</c> refused.</summary>
    public static async Task<int> RunAsync(string[] args, Func<string, string?> getEnvironmentVariable, TextWriter output, TextWriter error,
        CancellationToken ct = default)
    {
        var seedDev = args.Contains("--seed-dev");
        var positional = args.Where(a => a != "--seed-dev").ToArray();
        var connectionString = positional.Length > 0 ? positional[0] : getEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync($"Usage: DealerPlatform.Migrator <admin-connection-string> [--seed-dev] (or set {ConnectionVariable})");
            return 1;
        }

        // Checked before anything touches the database.
        if (seedDev && getEnvironmentVariable(AllowDevSeedVariable) != "1")
        {
            await error.WriteLineAsync(
                $"Refusing --seed-dev: it writes demo data. Set {AllowDevSeedVariable}=1 to confirm this is a development database. Nothing was changed.");
            return 2;
        }

        await DatabaseMigrator.MigrateAsync(connectionString, ct);
        await output.WriteLineAsync("Database migrated.");
        if (seedDev)
        {
            await DevSeed.RunAsync(connectionString, ct);
            await output.WriteLineAsync("Dev data seeded.");
        }

        return 0;
    }
}
