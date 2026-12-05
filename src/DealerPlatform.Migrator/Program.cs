using DealerPlatform.Migrator;

var seedDev = args.Contains("--seed-dev");
var positional = args.Where(a => a != "--seed-dev").ToArray();
var connectionString = positional.Length > 0 ? positional[0] : Environment.GetEnvironmentVariable("DEALERPLATFORM_ADMIN_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Usage: DealerPlatform.Migrator <admin-connection-string> [--seed-dev] (or set DEALERPLATFORM_ADMIN_CONNECTION)");
    return 1;
}

await DatabaseMigrator.MigrateAsync(connectionString);
Console.WriteLine("Database migrated.");
if (seedDev)
{
    await DevSeed.RunAsync(connectionString);
    Console.WriteLine("Dev data seeded.");
}

return 0;
