using DealerPlatform.AppHost;

// Local development only (Plan 5 Task 1): SQL Server, RabbitMQ and Redis in containers, the migrator, then the API and the Workers in the
// Development environment (their startup validation refuses development defaults anywhere else). Every secret below is a parameter Aspire
// generates on the first run and keeps in this machine's user secrets; nothing secret is committed.
var builder = DistributedApplication.CreateBuilder(args);

// The test fixture's pinned engine build (tests/DealerPlatform.Testing/SqlServerFixture.cs), with the data kept in a named volume.
var sql = builder.AddSqlServer("sql")
    .WithImageTag("2022-CU27-GDR2-ubuntu-22.04")
    .WithDataVolume();
var database = sql.AddDatabase("database", DevBootstrap.DatabaseName);
var rabbit = builder.AddRabbitMQ("rabbit");
var redis = builder.AddRedis("redis");

var logins = DevBootstrap.AddLogins(builder);
var operatorPassword = DevBootstrap.AddOperatorPassword(builder);
// The local key-encryption key (Security:Kek:Provider=Local, Encryption:LocalKek) wraps every data key and the Data Protection key ring in the
// database volume, so it is kept between runs; the unsubscribe-link signing key is shared by the API (verifies) and the Workers (issues).
var kek = DevBootstrap.AddKey(builder, "local-kek");
var unsubscribeKey = DevBootstrap.AddKey(builder, "unsubscribe-signing-key");

var migrator = builder.AddProject<Projects.DealerPlatform_Migrator>("migrator")
    .WaitFor(database)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment(DevBootstrap.AdminConnectionVariable, database)
    .WithEnvironment(DevBootstrap.AllowDevSeedVariable, "1")
    .WithEnvironment(DevBootstrap.OperatorPasswordVariable, operatorPassword)
    .WithEnvironment("Security__Kek__Provider", "Local")
    .WithEnvironment("Encryption__LocalKek", kek)
    .WithArgs(context => DevBootstrap.AddMigratorArgumentsAsync(context, database));

var api = builder.AddProject<Projects.DealerPlatform_Api>("api")
    .WaitForCompletion(migrator).WaitFor(redis)
    .WithDevLogins(migrator, database, [logins["dp_app"], logins["dp_identity"], logins["dp_platform"]])
    .WithEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .WithEnvironment("ConnectionStrings__App", DevBootstrap.ConnectionString(sql, logins["dp_app"]))
    .WithEnvironment("ConnectionStrings__Identity", DevBootstrap.ConnectionString(sql, logins["dp_identity"]))
    .WithEnvironment("ConnectionStrings__Platform", DevBootstrap.ConnectionString(sql, logins["dp_platform"]))
    // Reports read through the same dp_app login (ApiConnectionStrings requires it; ApplicationIntent=ReadOnly is added by the API).
    .WithEnvironment("ConnectionStrings__Reporting", DevBootstrap.ConnectionString(sql, logins["dp_app"]))
    .WithEnvironment("Redis__ConnectionString", redis)
    .WithEnvironment("Security__Kek__Provider", "Local")
    .WithEnvironment("Encryption__LocalKek", kek)
    .WithEnvironment("Crm__Unsubscribe__SigningKey", unsubscribeKey);

// The staff console's Vite dev server (Plan 6). `npm install` runs first (a separate installer resource), then `npm run dev`. The reference
// injects the API's address (API_HTTPS), which vite.config.ts proxies the server's paths to. Vite serves HTTPS with its own self-signed
// development certificate (the API's __Host- cookies need HTTPS), so the endpoint Aspire allocates is marked https.
builder.AddViteApp("web", "../DealerPlatform.Web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.UriScheme = "https")
    .WithReference(api)
    .WaitFor(api);

builder.AddProject<Projects.DealerPlatform_Workers>("workers")
    .WaitForCompletion(migrator).WaitFor(rabbit).WaitFor(redis)
    .WithDevLogins(migrator, database, [logins["dp_app"], logins["dp_relay"], logins["dp_scheduler"], logins["dp_killswitch"]])
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment("ConnectionStrings__App", DevBootstrap.ConnectionString(sql, logins["dp_app"]))
    .WithEnvironment("ConnectionStrings__Relay", DevBootstrap.ConnectionString(sql, logins["dp_relay"]))
    .WithEnvironment("ConnectionStrings__Scheduler", DevBootstrap.ConnectionString(sql, logins["dp_scheduler"]))
    .WithEnvironment("ConnectionStrings__KillSwitch", DevBootstrap.ConnectionString(sql, logins["dp_killswitch"]))
    .WithEnvironment("RabbitMq__Uri", rabbit)
    .WithEnvironment("Redis__ConnectionString", redis)
    .WithEnvironment("Security__Kek__Provider", "Local")
    .WithEnvironment("Encryption__LocalKek", kek)
    .WithEnvironment("Crm__Unsubscribe__SigningKey", unsubscribeKey);

builder.Build().Run();
