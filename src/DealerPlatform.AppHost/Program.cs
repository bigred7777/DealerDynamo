using DealerPlatform.AppHost;

// Local development only (Plan 5 Task 1): SQL Server, RabbitMQ and Redis in containers, the migrator, then the API and the Workers in the
// Development environment (their startup validation refuses development defaults anywhere else). Every secret below is a parameter Aspire
// generates on the first run and keeps in this machine's Aspire secrets file; nothing secret is committed. The API, Workers and Migrator are
// added by path (Aspire 17's AddDotnetProject): Aspire builds each project before starting it, and the AppHost has no project references to them.
var builder = DistributedApplication.CreateBuilder(args);

// The test fixture's pinned engine build (tests/DealerPlatform.Testing/SqlServerFixture.cs), with the data kept in a named volume.
var sql = builder.AddSqlServer("sql")
    .WithImageTag("2022-CU27-GDR2-ubuntu-22.04")
    .WithDataVolume();
var database = sql.AddDatabase("database", DevBootstrap.DatabaseName);
// The same image tags as the test fixtures (tests/DealerPlatform.Testing/RabbitMqFixture.cs and RedisFixture.cs): RabbitMQ is pinned; Redis
// uses the floating 7-alpine tag, as RedisFixture.cs does.
var rabbit = builder.AddRabbitMQ("rabbit")
    .WithImageTag("4.4.1-management-alpine");
var redis = builder.AddRedis("redis")
    .WithImageTag("7-alpine");

var logins = DevBootstrap.AddLogins(builder);
// Where the API writes account emails in local development (git-ignored; the web app's e2e suite reads it).
var devMailFolder = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", "DealerPlatform.Web", "playwright", ".mail"));
var operatorPassword = DevBootstrap.AddOperatorPassword(builder);
// The local key-encryption key (Security:Kek:Provider=Local, Encryption:LocalKek) wraps every data key and the Data Protection key ring in the
// database volume, so it is kept between runs; the unsubscribe-link signing key is shared by the API (verifies) and the Workers (issues).
var kek = DevBootstrap.AddKey(builder, "local-kek");
var unsubscribeKey = DevBootstrap.AddKey(builder, "unsubscribe-signing-key");
// The inbound webhooks' signing key (Crm:Webhooks:SigningKey, CRM daily work Task 17): generated on the first run and kept in the Aspire
// secrets file like the keys above, so a local run can post a signed inbound text or email (the end-to-end suite reads it with
// `aspire secret get Parameters:webhook-signing-key`). The API refuses every webhook while no key is set, as before.
var webhookSigningKey = DevBootstrap.AddKey(builder, "webhook-signing-key");

var migrator = builder.AddDotnetProject("migrator", "../DealerPlatform.Migrator/DealerPlatform.Migrator.csproj")
    .WaitFor(database)
    .WithEnvironment("DOTNET_ENVIRONMENT", "Development")
    .WithEnvironment(DevBootstrap.AdminConnectionVariable, database)
    .WithEnvironment(DevBootstrap.AllowDevSeedVariable, "1")
    .WithEnvironment(DevBootstrap.OperatorPasswordVariable, operatorPassword)
    .WithEnvironment("Security__Kek__Provider", "Local")
    .WithEnvironment("Encryption__LocalKek", kek)
    .WithArgs(context => DevBootstrap.AddMigratorArgumentsAsync(context, database));

var api = builder.AddDotnetProject("api", "../DealerPlatform.Api/DealerPlatform.Api.csproj")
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
    .WithEnvironment("Crm__Unsubscribe__SigningKey", unsubscribeKey)
    .WithEnvironment("Crm__Webhooks__SigningKey", webhookSigningKey);
// Plan 7 Task 11: account emails (invitations, password resets) are written to this git-ignored folder, one JSON file each, for the
// end-to-end tests and for opening an invitation by hand. The API accepts the setting in Development only. Only when running locally
// (`aspire run`), never in a published manifest: the path is this machine's.
if (builder.ExecutionContext.IsRunMode)
    api.WithEnvironment("Account__DevelopmentMailFolder", devMailFolder);

// The staff console's Vite dev server (Plan 6). `npm install` runs first (a separate installer resource), then `npm run dev`. The reference
// injects the API's address (API_HTTPS), which vite.config.ts proxies the server's paths to. Vite serves HTTPS with its own self-signed
// development certificate (the API's __Host- cookies need HTTPS), so the endpoint Aspire allocates is marked https.
builder.AddViteApp("web", "../DealerPlatform.Web")
    .WithNpm(install: true)
    .WithEndpoint("http", endpoint => endpoint.UriScheme = "https")
    .WithReference(api)
    .WaitFor(api);

builder.AddDotnetProject("workers", "../DealerPlatform.Workers/DealerPlatform.Workers.csproj")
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
