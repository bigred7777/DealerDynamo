using DealerPlatform.Migrator;

var connectionString = args.Length > 0 ? args[0] : Environment.GetEnvironmentVariable("DEALERPLATFORM_ADMIN_CONNECTION");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.Error.WriteLine("Usage: DealerPlatform.Migrator <admin-connection-string> (or set DEALERPLATFORM_ADMIN_CONNECTION)");
    return 1;
}

await DatabaseMigrator.MigrateAsync(connectionString);
Console.WriteLine("Database migrated.");
return 0;
