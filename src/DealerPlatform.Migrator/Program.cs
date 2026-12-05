using DealerPlatform.Migrator;

return await MigratorCli.RunAsync(args, Environment.GetEnvironmentVariable, Console.Out, Console.Error);
