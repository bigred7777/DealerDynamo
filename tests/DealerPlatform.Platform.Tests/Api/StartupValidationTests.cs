using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using DealerPlatform.Workers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// M1: outside Development and Test, development defaults (Redis on localhost with prefix "dev", an empty RabbitMQ URI, account
/// links to https://localhost) fail at startup with a message naming the setting, never its value.
/// </summary>
[Collection("platform")]
public sealed class StartupValidationTests(PlatformFixture platform)
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static readonly Dictionary<string, string?> ValidApi = new()
    {
        ["Redis:ConnectionString"] = "redis.internal:6380,password=s3cret-redis,ssl=true",
        ["Redis:Environment"] = "prod",
        ["Account:PasswordResetUrl"] = "https://app.dealer.example/account/reset-password",
        ["Account:InviteUrl"] = "https://app.dealer.example/account/accept-invite",
        ["Security:Kek:Provider"] = "AzureKeyVault",
        ["Security:Kek:AzureKeyVault:KeyId"] = "https://kek-example.vault.azure.net/keys/dp-kek",
        ["Crm:Webhooks:SigningKey"] = "s3cret-webhook-signing-key-0123456789abcdef",
        ["Crm:Unsubscribe:SigningKey"] = "s3cret-unsubscribe-signing-key-0123456789abcdef",
        ["Crm:Unsubscribe:PublicBaseUrl"] = "https://app.dealer.example",
        ["Webhooks:PublicBaseUrl"] = "https://hooks.dealer.example",
    };

    private static readonly Dictionary<string, string?> ValidWorkers = new()
    {
        ["Redis:ConnectionString"] = "redis.internal:6380,password=s3cret-redis,ssl=true",
        ["Redis:Environment"] = "prod",
        ["RabbitMq:Uri"] = "amqps://worker:s3cret-amqp@mq.internal:5671/dealer",
        ["ConnectionStrings:Scheduler"] = "Server=sql.internal;Database=dp;User ID=dp_scheduler;Password=s3cret-sql",
        ["ConnectionStrings:KillSwitch"] = "Server=sql.internal;Database=dp;User ID=dp_killswitch;Password=s3cret-sql",
        ["Crm:Unsubscribe:SigningKey"] = "s3cret-unsubscribe-signing-key-0123456789abcdef",
        ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
        ["Security:Kek:Provider"] = "AzureKeyVault",
        ["Security:Kek:AzureKeyVault:KeyId"] = "https://kek-example.vault.azure.net/keys/dp-kek",
        ["Webhooks:PublicBaseUrl"] = "https://hooks.dealer.example",
    };

    private static IConfiguration Config(Dictionary<string, string?> values, string? key = null, string? value = null)
    {
        var copy = new Dictionary<string, string?>(values);
        if (key is not null) copy[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(copy).Build();
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public void Development_and_test_accept_the_defaults(string environment)
    {
        StartupValidation.Validate(Config([]), new Env(environment));
        WorkersStartupValidation.Validate(Config([]), new Env(environment));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void Explicit_settings_are_accepted(string environment)
    {
        StartupValidation.Validate(Config(ValidApi), new Env(environment));
        WorkersStartupValidation.Validate(Config(ValidWorkers), new Env(environment));
    }

    [Theory]
    [InlineData("Redis:ConnectionString", null)]
    [InlineData("Redis:ConnectionString", " ")]
    [InlineData("Redis:Environment", null)]
    [InlineData("Redis:Environment", "dev")]
    [InlineData("Account:PasswordResetUrl", null)]
    [InlineData("Account:PasswordResetUrl", "https://localhost/account/reset-password")]
    [InlineData("Account:PasswordResetUrl", "http://app.dealer.example/account/reset-password")]
    [InlineData("Account:PasswordResetUrl", "/account/reset-password")]
    [InlineData("Account:InviteUrl", "https://127.0.0.1/account/accept-invite")]
    [InlineData("Crm:Webhooks:SigningKey", null)]
    [InlineData("Crm:Webhooks:SigningKey", "")]
    [InlineData("Crm:Webhooks:SigningKey", "s3cret-too-short")]
    [InlineData("Crm:Unsubscribe:SigningKey", null)]
    [InlineData("Crm:Unsubscribe:SigningKey", "s3cret-too-short")]
    [InlineData("Crm:Unsubscribe:PreviousSigningKey", "s3cret-too-short")]
    [InlineData("Crm:Unsubscribe:PublicBaseUrl", null)]
    [InlineData("Crm:Unsubscribe:PublicBaseUrl", "https://localhost")]
    [InlineData("Crm:Unsubscribe:PublicBaseUrl", "http://app.dealer.example")]
    [InlineData("Crm:Unsubscribe:PublicBaseUrl", "/relative")]
    [InlineData("Webhooks:PublicBaseUrl", "http://hooks.dealer.example")]
    [InlineData("Webhooks:PublicBaseUrl", "https://localhost")]
    [InlineData("Webhooks:PublicBaseUrl", "https://127.0.0.1:8443")]
    [InlineData("Webhooks:PublicBaseUrl", "https://[::1]")]
    [InlineData("Webhooks:PublicBaseUrl", "https://hooks.dealer.example/?x=1")]
    public void Api_refuses_development_defaults_outside_development(string key, string? value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => StartupValidation.Validate(Config(ValidApi, key, value), new Env("Production")));
        Assert.Contains($"'{key}'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, value);
    }

    /// <summary>Plan 7 Task 11: the development mail folder refuses to start anywhere but Development (Test included), naming the setting, never its value.</summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    [InlineData(StartupValidation.TestEnvironment)]
    public void Api_refuses_the_development_mail_folder_outside_development(string environment)
    {
        const string Folder = "/home/s3cret-dev/mail-folder";
        var e = Assert.Throws<InvalidOperationException>(() =>
            StartupValidation.Validate(Config(ValidApi, "Account:DevelopmentMailFolder", Folder), new Env(environment)));
        Assert.Contains("'Account:DevelopmentMailFolder'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, Folder);
    }

    [Fact]
    public void Development_accepts_the_development_mail_folder() =>
        StartupValidation.Validate(Config([], "Account:DevelopmentMailFolder", "/home/s3cret-dev/mail-folder"), new Env("Development"));

    [Theory]
    [InlineData("Redis:ConnectionString", null)]
    [InlineData("Redis:Environment", "dev")]
    [InlineData("RabbitMq:Uri", null)]
    [InlineData("RabbitMq:Uri", "")]
    [InlineData("RabbitMq:Uri", "not a uri")]
    [InlineData("RabbitMq:Uri", "https://mq.internal/")]
    [InlineData("ConnectionStrings:Scheduler", null)]
    [InlineData("ConnectionStrings:Scheduler", " ")]
    [InlineData("ConnectionStrings:KillSwitch", null)]
    [InlineData("ConnectionStrings:KillSwitch", " ")]
    [InlineData("Crm:Unsubscribe:SigningKey", null)]
    [InlineData("Crm:Unsubscribe:SigningKey", "s3cret-too-short")]
    [InlineData("Crm:Unsubscribe:PublicBaseUrl", "https://127.0.0.1")]
    [InlineData("Security:Kek:Provider", null)]
    [InlineData("Security:Kek:Provider", "s3cret-provider")]
    [InlineData("Security:Kek:AzureKeyVault:KeyId", null)]
    [InlineData("Security:Kek:AzureKeyVault:KeyId", "https://kek-example.vault.azure.net/secrets/s3cret-name")]
    [InlineData("Webhooks:PublicBaseUrl", "http://hooks.dealer.example")]
    [InlineData("Webhooks:PublicBaseUrl", "https://localhost")]
    [InlineData("Webhooks:PublicBaseUrl", "https://127.0.0.1")]
    public void Workers_refuse_development_defaults_outside_development(string key, string? value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => WorkersStartupValidation.Validate(Config(ValidWorkers, key, value), new Env("Staging")));
        Assert.Contains($"'{key}'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, value);
    }

    /// <summary>
    /// Plan 4 Task 15: <c>Webhooks:PublicBaseUrl</c> stays optional (required lazily, by the first Twilio send or webhook), and Development keeps
    /// any absolute http(s) origin (a tunnel, or http://localhost), but a malformed one is refused in every environment.
    /// </summary>
    [Fact]
    public void Webhooks_public_base_url_is_optional_and_development_keeps_local_origins()
    {
        var withoutApi = new Dictionary<string, string?>(ValidApi);
        withoutApi.Remove("Webhooks:PublicBaseUrl");
        var withoutWorkers = new Dictionary<string, string?>(ValidWorkers);
        withoutWorkers.Remove("Webhooks:PublicBaseUrl");
        StartupValidation.Validate(Config(withoutApi), new Env("Production"));
        WorkersStartupValidation.Validate(Config(withoutWorkers), new Env("Production"));
        foreach (var local in new[] { "http://localhost:5000", "https://localhost", "http://127.0.0.1:8080" })
        {
            StartupValidation.Validate(Config([], "Webhooks:PublicBaseUrl", local), new Env("Development"));
            WorkersStartupValidation.Validate(Config([], "Webhooks:PublicBaseUrl", local), new Env("Test"));
        }

        foreach (var environment in new[] { "Development", "Production" })
        {
            var e = Assert.Throws<InvalidOperationException>(() =>
                WorkersStartupValidation.Validate(Config(environment == "Development" ? [] : ValidWorkers, "Webhooks:PublicBaseUrl", "ftp://hooks.dealer.example"), new Env(environment)));
            Assert.Contains("'Webhooks:PublicBaseUrl'", e.Message, StringComparison.Ordinal);
        }
    }

    /// <summary>Plan 4 Task 15 (carried requirement 1): the Workers decrypt provider secrets, so they choose their KEK as the API does.</summary>
    [Fact]
    public void Workers_need_a_kek_provider_outside_development_and_the_local_kek_must_be_allowed()
    {
        var local = new Dictionary<string, string?>(ValidWorkers) { ["Security:Kek:Provider"] = "Local", ["Security:Kek:AzureKeyVault:KeyId"] = null };
        var e = Assert.Throws<InvalidOperationException>(() => WorkersStartupValidation.Validate(Config(local), new Env("Production")));
        Assert.Contains("'Security:AllowLocalKek'", e.Message, StringComparison.Ordinal);
        local["Security:AllowLocalKek"] = "true";
        WorkersStartupValidation.Validate(Config(local), new Env("Production"));
        WorkersStartupValidation.Validate(Config([]), new Env("Development"));
    }

    [Fact]
    public void A_short_webhook_signing_key_is_refused_in_development_too()
    {
        var e = Assert.Throws<InvalidOperationException>(() =>
            StartupValidation.Validate(Config([], "Crm:Webhooks:SigningKey", "s3cret-short"), new Env("Development")));
        Assert.Contains("'Crm:Webhooks:SigningKey'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, "s3cret-short");
    }

    [Fact]
    public void A_short_previous_webhook_signing_key_is_refused_in_development_too()
    {
        var e = Assert.Throws<InvalidOperationException>(() =>
            StartupValidation.Validate(Config([], "Crm:Webhooks:PreviousSigningKey", "s3cret-short"), new Env("Development")));
        Assert.Contains("'Crm:Webhooks:PreviousSigningKey'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, "s3cret-short");
        StartupValidation.Validate(Config(ValidApi, "Crm:Webhooks:PreviousSigningKey", "s3cret-previous-webhook-key-0123456789abcdef"), new Env("Production"));
    }

    [Fact]
    public void Webhook_signature_accepts_the_current_or_previous_key_only()
    {
        const string current = "s3cret-current-webhook-key-0123456789abcdef";
        const string previous = "s3cret-previous-webhook-key-0123456789abcdef";
        var body = "{\"x\":1}"u8.ToArray();
        var options = new DealerPlatform.Api.Webhooks.WebhookOptions { SigningKey = current, PreviousSigningKey = previous };
        Assert.True(DealerPlatform.Api.Webhooks.WebhookSignature.Verify(options, null, body, DealerPlatform.Api.Webhooks.WebhookSignature.Compute(current, body)));
        Assert.True(DealerPlatform.Api.Webhooks.WebhookSignature.Verify(options, null, body, DealerPlatform.Api.Webhooks.WebhookSignature.Compute(previous, body)));
        Assert.False(DealerPlatform.Api.Webhooks.WebhookSignature.Verify(options, null, body,
            DealerPlatform.Api.Webhooks.WebhookSignature.Compute("s3cret-other-webhook-key-0123456789abcdef", body)));
        Assert.True(DealerPlatform.Api.Webhooks.WebhookSignature.Verify(options, "r@x", body, DealerPlatform.Api.Webhooks.WebhookSignature.Compute(previous, "r@x", body)));
        // A short previous key never verifies (startup refuses it anyway).
        var shortPrevious = new DealerPlatform.Api.Webhooks.WebhookOptions { SigningKey = current, PreviousSigningKey = "short" };
        Assert.False(DealerPlatform.Api.Webhooks.WebhookSignature.Verify(shortPrevious, null, body, DealerPlatform.Api.Webhooks.WebhookSignature.Compute("short", body)));
    }

    [Fact]
    public void A_short_unsubscribe_key_is_refused_in_development_too()
    {
        foreach (var key in new[] { "Crm:Unsubscribe:SigningKey", "Crm:Unsubscribe:PreviousSigningKey" })
        {
            var api = Assert.Throws<InvalidOperationException>(() => StartupValidation.Validate(Config([], key, "s3cret-short"), new Env("Development")));
            var workers = Assert.Throws<InvalidOperationException>(() => WorkersStartupValidation.Validate(Config([], key, "s3cret-short"), new Env("Test")));
            foreach (var e in new[] { api, workers })
            {
                Assert.Contains($"'{key}'", e.Message, StringComparison.Ordinal);
                AssertNoValues(e.Message, "s3cret-short");
            }
        }
    }

    /// <summary>Final fix wave (T14): the Workers' job settings fail at startup, in every environment, naming the setting.</summary>
    [Theory]
    [InlineData("Crm:Onboarding:ReconcileBatchSize", "0")]
    [InlineData("Crm:ThirdPartyConsent:MaxOptOutRate", "2")]
    [InlineData("Crm:ThirdPartyConsent:Window", "-1.00:00:00")]
    [InlineData("Crm:Sending:LeaseDuration", "00:00:30")]
    [InlineData("Crm:Sending:MaxAttempts", "0")]
    public void Workers_job_settings_are_validated_at_startup(string key, string value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => WorkersStartupValidation.Validate(Config([], key, value), new Env("Development")));
        Assert.Contains($"'{key}'", e.Message, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => WorkersStartupValidation.Validate(Config(ValidWorkers, key, value), new Env("Production")));
    }

    /// <summary>
    /// Final fix wave (F9): outside Development and Test the Workers refuse to start unless the kill switch login can end an entitlement;
    /// Development and Test skip the check.
    /// </summary>
    [Fact]
    public async Task Workers_refuse_to_start_when_the_kill_switch_login_cannot_end_entitlements()
    {
        KillSwitchStartupCheck Check(string connectionString, string environment) => new(
            new DealerPlatform.Crm.Messaging.KillSwitchContexts(t => TenantScope.Create(platform.Sql, t, connectionString: connectionString)),
            new Env(environment), Microsoft.Extensions.Logging.Abstractions.NullLogger<KillSwitchStartupCheck>.Instance);
        // The dp_app login lacks the grant: refused, naming the setting only.
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Check(platform.Sql.AppConnectionString, "Production").StartAsync(default));
        Assert.Contains("'ConnectionStrings:KillSwitch'", e.Message, StringComparison.Ordinal);
        AssertNoValues(e.Message, platform.Sql.AppConnectionString);
        // The dp_killswitch login: starts. Test skips the check whatever the login.
        await Check(platform.Sql.KillSwitchConnectionString, "Production").StartAsync(default);
        await Check(platform.Sql.AppConnectionString, "Test").StartAsync(default);
    }

    /// <summary>
    /// People data encryption Task 7 (ruling Q8): the API and the Workers refuse to start on a database before rollout step (c) (the fingerprint
    /// still nullable, or the plain address without its default), naming the migrator and no value; the Test environment skips the check. Task 7
    /// review I1: also before the account half of step (c) and its procedures; Task 8: a database without the plain columns (step (d)) starts;
    /// final review: only with the completion marker of a migrator run.
    /// </summary>
    [Fact]
    public async Task Hosts_refuse_to_start_on_a_database_before_people_data_encryption_step_c()
    {
        DealerPlatform.Security.People.PeopleSchemaStartupCheck Check(string connectionString, string environment) => new(
            t => TenantScope.Create(platform.Sql, t, connectionString: connectionString), new Env(environment),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DealerPlatform.Security.People.PeopleSchemaStartupCheck>.Instance);

        // The test database is at step (c), read on the app login: starts.
        await Check(platform.Sql.AppConnectionString, "Production").StartAsync(default);

        // A database whose platform.User is as step (b) left it.
        await using var before = await ScratchDatabase.CreateAsync(platform.Sql, "BeforeStepC");
        await Db.ExecAsync(before.ConnectionString, "CREATE SCHEMA platform;");
        await Db.ExecAsync(before.ConnectionString, "CREATE TABLE platform.[User] (Id uniqueidentifier NOT NULL, Email nvarchar(320) NOT NULL, EmailFingerprint binary(32) NULL);");
        foreach (var environment in new[] { "Production", "Development" })
        {
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, environment).StartAsync(default));
            Assert.Contains("PeopleEncryptedRequired", e.Message, StringComparison.Ordinal);
            Assert.Contains("migrator", e.Message, StringComparison.Ordinal);
            AssertNoValues(e.Message, before.ConnectionString);
        }

        // The fingerprint required but the plain address without its default: still refused.
        await Db.ExecAsync(before.ConnectionString, "ALTER TABLE platform.[User] ALTER COLUMN EmailFingerprint binary(32) NOT NULL;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        await Db.ExecAsync(before.ConnectionString, "ALTER TABLE platform.[User] ADD CONSTRAINT DF_User_Email DEFAULT N'' FOR Email;");

        // Task 7 review I1: the platform half alone is not enough. No superseded procedure at all, or one with the body of a build before
        // step (c) (the run stopped before its account migrations and repeatables): refused. Refusing with 50162: starts.
        var noProcedure = await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        Assert.Contains("IdentityInviteFingerprintRequired", noProcedure.Message, StringComparison.Ordinal);
        await Db.ExecAsync(before.ConnectionString, "CREATE SCHEMA [identity];");
        await Db.ExecAsync(before.ConnectionString, "CREATE TABLE [identity].Probe (Id int NOT NULL);");
        await Db.ExecAsync(before.ConnectionString, """
            CREATE PROCEDURE [identity].usp_CreateInvite @UserId uniqueidentifier, @RawToken varbinary(32) OUTPUT AS
            BEGIN
                SET XACT_ABORT ON;
                INSERT [identity].Probe (Id) VALUES (1); -- an older body writes before it fails: the probe's transaction undoes it
                THROW 50041, N'user not found in this tenant.', 1;
            END
            """);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        Assert.Equal(0, (int)(await Db.ScalarAsync(before.ConnectionString, "SELECT COUNT(*) FROM [identity].Probe"))!);
        await Db.ExecAsync(before.ConnectionString, """
            ALTER PROCEDURE [identity].usp_CreateInvite @UserId uniqueidentifier, @RawToken varbinary(32) OUTPUT AS
            BEGIN
                SET @RawToken = NULL;
                THROW 50162, N'superseded.', 1;
            END
            """);
        // Final review (Task 9 review I1): and the completion marker of a migrator run that exited 0 with step (c) applied in full. No marker
        // table, or no marker row (a run that died after its repeatable 108, in a later repeatable, the policy rebuild or the grants): refused.
        var noMarker = await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        Assert.Contains("no migrator run has completed since", noMarker.Message, StringComparison.Ordinal);
        await Db.ExecAsync(before.ConnectionString, "CREATE TABLE platform.MigratorMarker (Name nvarchar(100) NOT NULL PRIMARY KEY, RecordedAt datetime2(3) NOT NULL);");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        await Db.ExecAsync(before.ConnectionString, "INSERT platform.MigratorMarker (Name, RecordedAt) VALUES (N'SomethingElse', SYSUTCDATETIME());");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        await Db.ExecAsync(before.ConnectionString,
            $"INSERT platform.MigratorMarker (Name, RecordedAt) VALUES (N'{DealerPlatform.Security.People.PeopleSchemaStartupCheck.CompletedRunMarker}', SYSUTCDATETIME());");
        await Check(before.ConnectionString, "Production").StartAsync(default);

        // Task 8 (ruling Q4): rollout step (d), the plain columns gone: starts.
        await Db.ExecAsync(before.ConnectionString, "ALTER TABLE platform.[User] DROP CONSTRAINT DF_User_Email;");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Check(before.ConnectionString, "Production").StartAsync(default));
        await Db.ExecAsync(before.ConnectionString, "ALTER TABLE platform.[User] DROP COLUMN Email;");
        await Check(before.ConnectionString, "Production").StartAsync(default);

        // Test skips the check whatever the database.
        await Db.ExecAsync(before.ConnectionString, "DROP TABLE platform.[User];");
        await Check(before.ConnectionString, "Test").StartAsync(default);
    }

    /// <summary>Both hosts register the step (c) check.</summary>
    [Fact]
    public async Task Both_hosts_register_the_people_data_encryption_step_c_check()
    {
        await using (var api = new ApiFactory(platform))
            Assert.Contains(api.Services.GetServices<IHostedService>(), s => s is DealerPlatform.Security.People.PeopleSchemaStartupCheck);

        using var workers = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
            ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
            ["ConnectionStrings:KillSwitch"] = platform.Sql.KillSwitchConnectionString,
            ["Security:Kek:Provider"] = "Local",
            ["Security:AllowLocalKek"] = "true",
            ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..8],
        }).Build();
        Assert.Contains(workers.Services.GetServices<IHostedService>(), s => s is DealerPlatform.Security.People.PeopleSchemaStartupCheck);
    }

    private static void AssertNoValues(string message, string? value)
    {
        Assert.DoesNotContain("s3cret", message, StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(value) && value.Length > 3)
            Assert.DoesNotContain(value, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_host_outside_development_fails_to_start_on_a_localhost_account_link()
    {
        // The committed appsettings.json carries https://localhost links (development defaults).
        await using var api = new ApiFactory(platform);
        var factory = api.WithWebHostBuilder(b => b.UseEnvironment("Staging"));

        var e = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("'Account:PasswordResetUrl'", e.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Workers_host_outside_development_fails_to_start_without_a_rabbitmq_uri()
    {
        var e = Assert.Throws<InvalidOperationException>(() => WorkersHost.CreateBuilder(["--environment=Staging"], new Dictionary<string, string?>
        {
            ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
            ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
            ["Redis:Environment"] = "staging-test",
        }));

        Assert.Contains("'RabbitMq:Uri'", e.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Task 1 review M3: the people schema check steps aside only for the build-time OpenAPI generator, recognised by its entry assembly's exact
    /// name. Any other assembly, a name that differs only by letter case, and a missing entry assembly (some native hosts) run the check.
    /// </summary>
    [Fact]
    public void The_people_schema_check_steps_aside_only_for_the_openapi_generator()
    {
        static System.Reflection.Assembly Named(string name) =>
            System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(new System.Reflection.AssemblyName(name), System.Reflection.Emit.AssemblyBuilderAccess.Run);

        Assert.True(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(Named("GetDocument.Insider")));
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(Named("getdocument.insider")));
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(Named("GetDocument.Insider.Fake")));
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(null));
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(typeof(ApiEntryPoint).Assembly));
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(typeof(WorkersHost).Assembly));
        // This test process is not the generator, so the check runs here.
        Assert.False(DealerPlatform.Security.People.PeopleSchemaStartupCheck.IsOpenApiDocumentGenerator(System.Reflection.Assembly.GetEntryAssembly()));
    }
}
