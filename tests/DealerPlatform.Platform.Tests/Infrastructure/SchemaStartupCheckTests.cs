using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Data;
using DealerPlatform.Data.Sql;
using DealerPlatform.Identity.Schema;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Migrator;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Infrastructure;

/// <summary>
/// The API and the Workers run only against a database that has every migration of their build. Out-of-date, newer and unreachable databases are
/// databases of their own on the fixture's server: most hold only the two history tables and the reader, two hold the whole schema.
/// </summary>
[Collection("platform")]
public sealed class SchemaStartupCheckTests(PlatformFixture platform)
{
    private const string Unreachable = "Server=127.0.0.1,1;Database=secret-db;User Id=secret-login;Password=secret-password;Encrypt=false;Connect Timeout=1";

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public bool Stopped { get; private set; }
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => Stopped = true;
    }

    /// <summary>One check on a connection string, with everything it logs.</summary>
    private sealed class Subject : IDisposable
    {
        private readonly CapturingLoggerProvider _logs = new();
        private readonly LoggerFactory _factory;

        public Subject(PlatformFixture platform, SchemaCheckOptions options, string environment = "Production")
        {
            _factory = new LoggerFactory([_logs]);
            Check = new SchemaStartupCheck(options, Gate,
                t => TenantScope.Create(platform.Sql, t, connectionString: options.ConnectionString),
                new Env(environment), Lifetime, _factory.CreateLogger<SchemaStartupCheck>());
        }

        public SchemaGate Gate { get; } = new();
        public Lifetime Lifetime { get; } = new();
        public SchemaStartupCheck Check { get; }

        public string[] Lines(LogLevel level) => [.. _logs.Entries.Where(e => e.Level == level).Select(e => e.Message)];

        public string All => string.Join("\n", _logs.Entries.Select(e => e.AllText));

        public void Dispose()
        {
            Check.Dispose();
            _factory.Dispose();
        }
    }

    private static SchemaCheckOptions Fast(string connectionString, bool holdStart = false) => new(connectionString)
    {
        HoldStart = holdStart,
        StartPause = TimeSpan.FromMilliseconds(20),
        RetryInterval = TimeSpan.FromMilliseconds(100),
    };

    /// <summary>A database with the two history tables, as after a full migrator run of this build, and the reader; no other table.</summary>
    private async Task<ScratchDatabase> HistoryAsync(bool reader = true, bool accounts = true)
    {
        var db = await ScratchDatabase.CreateAsync(platform.Sql, "Schema");
        await Db.ExecAsync(db.ConnectionString, "CREATE SCHEMA platform;");
        await Db.ExecAsync(db.ConnectionString, "CREATE SCHEMA [identity];");
        const string Columns = "(MigrationId nvarchar(150) NOT NULL PRIMARY KEY, ProductVersion nvarchar(32) NOT NULL)";
        await Db.ExecAsync(db.ConnectionString, $"CREATE TABLE dbo.__EFMigrationsHistory {Columns};");
        await AddAsync(db, "dbo.__EFMigrationsHistory", SchemaMigrations.OfThisBuild.Platform);
        if (accounts)
        {
            await Db.ExecAsync(db.ConnectionString, $"CREATE TABLE [identity].__AccountsMigrationsHistory {Columns};");
            await AddAsync(db, "[identity].__AccountsMigrationsHistory", SchemaMigrations.OfThisBuild.Accounts);
        }

        if (reader)
            foreach (var batch in SqlScripts.GetBatches("122_usp_list_applied_migrations"))
                await Db.ExecAsync(db.ConnectionString, batch);
        return db;
    }

    private static async Task AddAsync(ScratchDatabase db, string table, IEnumerable<string> ids)
    {
        foreach (var id in ids)
            await Db.ExecAsync(db.ConnectionString, $"INSERT {table} (MigrationId, ProductVersion) VALUES (@id, N'10.0.16');", ("@id", id));
    }

    private static Task RemoveAsync(ScratchDatabase db, string id) => Db.ExecAsync(db.ConnectionString, """
        DELETE dbo.__EFMigrationsHistory WHERE MigrationId = @id;
        DELETE [identity].__AccountsMigrationsHistory WHERE MigrationId = @id;
        """, ("@id", id));

    /// <summary>Takes a database away from everybody, or gives it back: an outage of this database alone.</summary>
    private async Task SetOnlineAsync(ScratchDatabase db, bool online)
    {
        var master = new SqlConnectionStringBuilder(platform.Sql.AdminConnectionString) { InitialCatalog = "master" }.ConnectionString;
        await Db.ExecAsync(master, $"ALTER DATABASE [{db.Name}] SET {(online ? "ONLINE" : "OFFLINE WITH ROLLBACK IMMEDIATE")};");
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Window;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting until " + what);
            await Task.Delay(50);
        }
    }

    private static void AssertNothingSecret(string text, string connectionString)
    {
        var parts = new SqlConnectionStringBuilder(connectionString);
        text = text.Replace(typeof(SchemaStartupCheck).Namespace!, "", StringComparison.Ordinal); // the log category; the shared database's name is in it
        // SQL Server quotes a login's name in its messages ("Login failed for user 'sa'"); "sa" alone is in ordinary words.
        foreach (var value in new[] { parts.DataSource, parts.InitialCatalog, $"'{parts.UserID}'", parts.Password })
            Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Missing_migrations_of_either_chain_refuse_to_start(bool platformChain, bool accountChain)
    {
        // Ordinary migrations, not the last ones: what is missing is a set, not a tail.
        const string Platform = "20261213112349_PlatformListInvitations", Accounts = "20261214023533_IdentityTwoFactorReset";
        await using var db = await HistoryAsync();
        if (platformChain) await RemoveAsync(db, Platform);
        if (accountChain) await RemoveAsync(db, Accounts);

        foreach (var hold in new[] { false, true })
        {
            using var subject = new Subject(platform, Fast(db.ConnectionString, hold));
            var e = await Assert.ThrowsAsync<SchemaNotCurrentException>(() => subject.Check.StartingAsync(default));

            Assert.Equal(SchemaState.Refused, subject.Gate.State);
            var expected = new List<string>();
            if (platformChain) expected.Add($"The database is missing 1 platform migration(s) of this build: {Platform}. Run the migrator before starting this build.");
            if (accountChain) expected.Add($"The database is missing 1 account migration(s) of this build: {Accounts}. Run the migrator before starting this build.");
            Assert.Equal(expected, subject.Lines(LogLevel.Error));
            Assert.Contains("Run the migrator", e.Message, StringComparison.Ordinal);
            Assert.Null(e.InnerException);
            AssertNothingSecret(subject.All + e, db.ConnectionString);
        }
    }

    [Fact]
    public async Task A_database_held_before_step_d_is_refused_with_the_way_out()
    {
        await using var db = await HistoryAsync();
        var held = SchemaMigrations.OfThisBuild.Platform.SkipWhile(m => m != DatabaseMigrator.PeoplePlaintextRemovedMigration).ToList();
        Assert.Contains(held, m => m.EndsWith("_ShowroomVisitClientKey", StringComparison.Ordinal));
        foreach (var id in held.Append(DatabaseMigrator.IdentityInvitePlaintextRemovedMigration))
            await RemoveAsync(db, id);

        using var subject = new Subject(platform, Fast(db.ConnectionString));
        await Assert.ThrowsAsync<SchemaNotCurrentException>(() => subject.Check.StartingAsync(default));

        var errors = subject.Lines(LogLevel.Error);
        Assert.Equal(2, errors.Length);
        Assert.Contains($"missing {held.Count} platform", errors[0], StringComparison.Ordinal);
        Assert.All(held, id => Assert.Contains(id, errors[0], StringComparison.Ordinal));
        Assert.Contains(DatabaseMigrator.IdentityInvitePlaintextRemovedMigration, errors[1], StringComparison.Ordinal);
        Assert.All(errors, e => Assert.EndsWith(SchemaStartupCheck.HeldBackHint, e, StringComparison.Ordinal));
        Assert.Contains(DatabaseMigrator.RemovePlainPeopleSwitch, SchemaStartupCheck.HeldBackHint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_newer_database_starts_with_one_warning_unless_something_is_missing_too()
    {
        await using var db = await HistoryAsync();
        await AddAsync(db, "dbo.__EFMigrationsHistory", ["29991231000000_LaterPlatform"]);
        await AddAsync(db, "[identity].__AccountsMigrationsHistory", ["29991231000001_LaterAccounts"]);

        using (var subject = new Subject(platform, Fast(db.ConnectionString)))
        {
            await subject.Check.StartingAsync(default);
            Assert.Equal(SchemaState.Current, subject.Gate.State);
            var warning = Assert.Single(subject.Lines(LogLevel.Warning));
            Assert.Contains("2 migration(s) that this build does not know: 29991231000000_LaterPlatform, 29991231000001_LaterAccounts", warning, StringComparison.Ordinal);
            Assert.Empty(subject.Lines(LogLevel.Error));
        }

        await RemoveAsync(db, SchemaMigrations.OfThisBuild.Platform[^1]);
        using var refused = new Subject(platform, Fast(db.ConnectionString));
        await Assert.ThrowsAsync<SchemaNotCurrentException>(() => refused.Check.StartingAsync(default));
        Assert.Single(refused.Lines(LogLevel.Error));
    }

    /// <summary>No reader (2812), no account history (208), a login without the permission (229): refused at once, claiming nothing about migrations.</summary>
    [Theory]
    [InlineData(2812)]
    [InlineData(208)]
    [InlineData(229)]
    public async Task A_history_that_cannot_be_read_refuses_without_claiming_that_migrations_are_missing(int error)
    {
        await using var db = await HistoryAsync(reader: error != 2812, accounts: error != 208);
        var connectionString = error == 229 ? platform.Sql.RelayConnectionString : db.ConnectionString;
        foreach (var hold in new[] { false, true })
        {
            using var subject = new Subject(platform, Fast(connectionString, hold));
            await Assert.ThrowsAsync<SchemaNotCurrentException>(() => subject.Check.StartingAsync(default));

            Assert.Equal(SchemaState.Refused, subject.Gate.State);
            var line = Assert.Single(subject.Lines(LogLevel.Error));
            Assert.Contains($"cannot be read by the application's login (SQL error {error})", line, StringComparison.Ordinal);
            Assert.DoesNotContain("missing", line, StringComparison.Ordinal);
            AssertNothingSecret(subject.All, connectionString);
        }
    }

    [Fact]
    public async Task The_workers_start_is_held_while_the_database_is_away_and_goes_on_when_it_is_back()
    {
        await using var db = await HistoryAsync();
        await SetOnlineAsync(db, online: false);
        using var subject = new Subject(platform, Fast(db.ConnectionString, holdStart: true));

        var starting = subject.Check.StartingAsync(default);
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        Assert.False(starting.IsCompleted);
        Assert.Equal(SchemaState.NotVerified, subject.Gate.State);
        var warning = Assert.Single(subject.Lines(LogLevel.Warning)); // many attempts, one warning a minute
        Assert.Contains("cannot be reached (SQL error ", warning, StringComparison.Ordinal);
        Assert.Empty(subject.Lines(LogLevel.Error));

        await SetOnlineAsync(db, online: true);
        await starting.WaitAsync(Window);
        Assert.Equal(SchemaState.Current, subject.Gate.State);
        AssertNothingSecret(subject.All, db.ConnectionString);
    }

    [Fact]
    public async Task A_held_start_repeats_its_warning_and_ends_when_the_host_is_told_to_stop()
    {
        using var subject = new Subject(platform, Fast(Unreachable, holdStart: true) with { WarningInterval = TimeSpan.FromMilliseconds(300) });
        using var stop = new CancellationTokenSource();

        var starting = subject.Check.StartingAsync(stop.Token);
        await WaitUntilAsync(() => subject.Lines(LogLevel.Warning).Length >= 2, "the warning is repeated");
        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(Window));
        AssertNothingSecret(subject.All, Unreachable);
        Assert.DoesNotContain("migration(s)", subject.All, StringComparison.Ordinal);
    }

    /// <summary>
    /// A host that started without an answer applies the people check's test too once the database answers: this one has every migration on
    /// record but no table at all, so it is refused with that check's own message.
    /// </summary>
    [Fact]
    public async Task A_late_answer_includes_the_people_check()
    {
        await using var db = await HistoryAsync();
        await SetOnlineAsync(db, online: false);
        using var subject = new Subject(platform, Fast(db.ConnectionString));
        await subject.Check.StartingAsync(default);
        Assert.Equal(SchemaState.NotVerified, subject.Gate.State);
        Assert.Contains("cannot be reached", Assert.Single(subject.Lines(LogLevel.Error)), StringComparison.Ordinal);

        // Meanwhile the people check steps aside instead of ending the process.
        var people = new PeopleSchemaStartupCheck(t => TenantScope.Create(platform.Sql, t, connectionString: Unreachable), new Env("Production"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<PeopleSchemaStartupCheck>.Instance, subject.Gate);
        await people.StartAsync(default);

        await SetOnlineAsync(db, online: true);
        await WaitUntilAsync(() => subject.Lifetime.Stopped, "the host is stopped");
        Assert.Equal(SchemaState.Refused, subject.Gate.State);
        Assert.Contains("rollout step (c)", subject.Lines(LogLevel.Error)[^1], StringComparison.Ordinal);
    }

    /// <summary>
    /// The real API on a database that is away at start-up: it is alive, not ready, and answers nothing else; once the database is back it
    /// serves; if the database turns out to lack a migration it stops, refused (Program returns 1).
    /// </summary>
    [Fact]
    public async Task The_api_serves_nothing_until_the_schema_is_verified_and_stops_when_it_is_out_of_date()
    {
        await using var db = await ScratchDatabase.CreateAsync(platform.Sql, "SchemaApi");
        await DatabaseMigrator.MigrateAsync(db.ConnectionString);
        await Db.ExecAsync(db.ConnectionString, "CREATE USER [dp_app_test] FOR LOGIN [dp_app_test]; ALTER ROLE dp_app ADD MEMBER [dp_app_test];");
        var app = new SqlConnectionStringBuilder(platform.Sql.AppConnectionString) { InitialCatalog = db.Name }.ConnectionString;

        foreach (var outOfDate in new[] { false, true })
        {
            if (outOfDate)
                await RemoveAsync(db, SchemaMigrations.OfThisBuild.Platform[^1]);
            await SetOnlineAsync(db, online: false);
            await using var api = new ApiFactory(platform);
            await using var host = api.WithWebHostBuilder(b =>
            {
                b.UseSetting("ConnectionStrings:App", app);
                b.ConfigureTestServices(s => s.AddSingleton(Fast(app)));
            });
            var client = host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
            var gate = host.Services.GetRequiredService<SchemaGate>();
            var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            using (var ready = await client.GetAsync("/health/ready"))
            {
                Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
                Assert.Equal("Unhealthy", await CheckAsync(ready, "schema"));
            }

            foreach (var path in new[] { "/api/me", "/", "/health/other" })
            {
                using var refused = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
                Assert.Equal("application/problem+json", refused.Content.Headers.ContentType?.MediaType);
                Assert.Equal(ProblemTypes.ServiceUnavailable, (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString());
                Assert.Equal(TimeSpan.FromSeconds(5), refused.Headers.RetryAfter?.Delta);
            }

            var logged = api.Logs.Entries.Where(e => e.Category == typeof(SchemaStartupCheck).FullName).ToList();
            Assert.Contains("cannot be reached (SQL error ", Assert.Single(logged, e => e.Level == LogLevel.Error).Message, StringComparison.Ordinal);
            AssertNothingSecret(string.Join("\n", logged.Select(e => e.AllText)), app);

            await SetOnlineAsync(db, online: true);
            if (outOfDate)
            {
                await WaitUntilAsync(() => stopping.IsCancellationRequested, "the API stops");
                Assert.Equal(SchemaState.Refused, gate.State);
                Assert.Contains(api.Logs.Entries, e => e.Level == LogLevel.Error
                    && e.Message.Contains(SchemaMigrations.OfThisBuild.Platform[^1], StringComparison.Ordinal));
                continue;
            }

            await WaitUntilAsync(() => gate.IsCurrent, "the schema is verified");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
            using var healthy = await client.GetAsync("/health/ready");
            Assert.Equal(HttpStatusCode.OK, healthy.StatusCode);
            Assert.Equal("Healthy", await CheckAsync(healthy, "schema"));
        }
    }

    [Fact]
    public async Task The_api_refuses_to_start_on_a_database_that_is_missing_a_migration()
    {
        await using var db = await HistoryAsync();
        await RemoveAsync(db, SchemaMigrations.OfThisBuild.Platform[^1]);
        await using var api = new ApiFactory(platform);
        await using var host = api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton(new SchemaCheckOptions(db.ConnectionString))));

        // Program ends with 1 (RunWithSchemaCheckAsync, below) instead of throwing, so the factory only finds a server that never started.
        Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Contains(api.Logs.Entries, e => e.Level == LogLevel.Error
            && e.Message.Contains(SchemaMigrations.OfThisBuild.Platform[^1], StringComparison.Ordinal));
        Assert.DoesNotContain(api.Logs.Entries, e => e.Message.Contains("Now listening", StringComparison.Ordinal));
    }

    /// <summary>What both Program files return: a bare host with the check, run to its end.</summary>
    private sealed class Runner
    {
        private readonly IHost _host;
        private readonly CapturingLoggerProvider _logs = new();

        public Runner(PlatformFixture platform, SchemaCheckOptions options, string? peopleDatabase = null, IHostedService? other = null)
        {
            var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Production" });
            builder.Logging.AddProvider(_logs);
            builder.Services.AddSingleton<Func<Guid, PlatformDbContext>>(
                t => TenantScope.Create(platform.Sql, t, connectionString: peopleDatabase ?? options.ConnectionString));
            builder.Services.AddSchemaStartupCheck(options);
            if (peopleDatabase is not null)
                builder.Services.AddHostedService<PeopleSchemaStartupCheck>();
            if (other is not null)
                builder.Services.AddSingleton(other);
            _host = builder.Build();
            Lifetime = _host.Services.GetRequiredService<IHostApplicationLifetime>();
        }

        public IHostApplicationLifetime Lifetime { get; }

        public string Logs => string.Join("\n", _logs.Entries.Select(e => e.AllText));

        public Task<int> RunAsync() => _host.RunWithSchemaCheckAsync().WaitAsync(Window);
    }

    private sealed class Fails : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("another fault");
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task A_refusal_ends_the_process_with_1_and_no_stack_trace()
    {
        await using var db = await HistoryAsync();

        // The people check's refusal (every migration on record, no table at all) ends the same way, with its own message.
        var people = new Runner(platform, Fast(db.ConnectionString), peopleDatabase: db.ConnectionString);
        Assert.Equal(1, await people.RunAsync());
        Assert.Contains("rollout step (c)", people.Logs, StringComparison.Ordinal);

        await RemoveAsync(db, SchemaMigrations.OfThisBuild.Platform[^1]);
        foreach (var hold in new[] { false, true })
        {
            var runner = new Runner(platform, Fast(db.ConnectionString, hold));
            Assert.Equal(1, await runner.RunAsync());
            Assert.Contains(SchemaMigrations.OfThisBuild.Platform[^1], runner.Logs, StringComparison.Ordinal);
            Assert.DoesNotContain("   at ", runner.Logs, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Being_told_to_stop_during_the_first_attempts_is_a_normal_end()
    {
        foreach (var hold in new[] { false, true })
        {
            var runner = new Runner(platform, Fast(Unreachable, hold) with { StartAttempts = int.MaxValue });
            var running = runner.RunAsync();
            await Task.Delay(300);
            Assert.False(running.IsCompleted);
            runner.Lifetime.StopApplication();
            Assert.Equal(0, await running);
        }
    }

    [Fact]
    public async Task Any_other_failure_to_start_is_still_thrown()
    {
        await using var db = await HistoryAsync();
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new Runner(platform, Fast(db.ConnectionString), other: new Fails()).RunAsync());
        Assert.Equal("another fault", e.Message);
    }

    [Fact]
    public async Task An_api_that_waits_says_so_again_at_every_interval()
    {
        using var subject = new Subject(platform, Fast(Unreachable) with { WarningInterval = TimeSpan.FromMilliseconds(300) });
        await subject.Check.StartingAsync(default);
        Assert.Single(subject.Lines(LogLevel.Error));

        await WaitUntilAsync(() => subject.Lines(LogLevel.Warning).Length >= 2, "the warning is repeated");

        Assert.All(subject.Lines(LogLevel.Warning), l => Assert.Matches(@"^The database still cannot be reached \(SQL error -?\d+\)", l));
        Assert.Single(subject.Lines(LogLevel.Error));
        AssertNothingSecret(subject.All, Unreachable);
        await subject.Check.StoppingAsync(default);
    }

    /// <summary>A server that takes the connection and never answers: the attempt's own limit holds, not the connection string's.</summary>
    [Fact]
    public async Task An_attempt_ends_in_time_on_a_server_that_hangs()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var hanging = $"Server=127.0.0.1,{((IPEndPoint)listener.LocalEndpoint).Port};Database=x;User Id=x;Password=x;Encrypt=false;Connect Timeout=60";
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var history = await SchemaHistory.ReadAsync(hanging, TimeSpan.FromSeconds(2), default);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
        Assert.Null(history.Applied);
        Assert.False(history.Unreadable);
        Assert.Contains(history.Reason, new[] { "time-out", "SQL error -2" });
    }

    /// <summary>The Workers as deployed: neither relay, consumers nor scheduler run before the answer; the health check says so.</summary>
    [Fact]
    public async Task The_workers_run_nothing_before_the_schema_is_verified()
    {
        IHost Build(SchemaCheckOptions? options)
        {
            var builder = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
            {
                ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
                ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
                ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
                ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
                ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
                ["ConnectionStrings:KillSwitch"] = platform.Sql.KillSwitchConnectionString,
                ["Security:Kek:Provider"] = "Local",
                ["Security:AllowLocalKek"] = "true",
                ["Encryption:LocalKek"] = IdentityTestHost.Kek,
                ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
                ["RabbitMq:ClientName"] = "schema-" + Guid.NewGuid().ToString("N")[..8],
                ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
                ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..12],
            });
            if (options is not null)
                builder.Services.AddSingleton(options);
            return builder.Build();
        }

        async Task<HealthStatus> SchemaHealthAsync(IHost host) =>
            (await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(r => r.Name == "schema")).Entries["schema"].Status;

        using (var held = Build(Fast(Unreachable, holdStart: true)))
        {
            var background = held.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToList();
            Assert.Contains(background, s => s is OutboxRelay);
            using var stop = new CancellationTokenSource();
            var starting = held.StartAsync(stop.Token);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(starting.IsCompleted);
            Assert.All(background, s => Assert.Null(s.ExecuteTask));
            Assert.Equal(HealthStatus.Unhealthy, await SchemaHealthAsync(held));
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => starting.WaitAsync(Window));
            Assert.All(background, s => Assert.Null(s.ExecuteTask));
        }

        await using (var db = await HistoryAsync())
        {
            await RemoveAsync(db, SchemaMigrations.OfThisBuild.Accounts[^1]);
            using var refused = Build(Fast(db.ConnectionString, holdStart: true));
            await Assert.ThrowsAsync<SchemaNotCurrentException>(() => refused.StartAsync());
            Assert.All(refused.Services.GetServices<IHostedService>().OfType<BackgroundService>(), s => Assert.Null(s.ExecuteTask));
        }

        // As registered: held, on the app login, and satisfied by the migrated database.
        using var host = Build(options: null);
        var registered = host.Services.GetRequiredService<SchemaCheckOptions>();
        Assert.True(registered.HoldStart);
        Assert.Equal(platform.Sql.AppConnectionString, registered.ConnectionString);
        await Assert.Single(host.Services.GetServices<IHostedService>().OfType<SchemaStartupCheck>()).StartingAsync(default);
        Assert.Equal(HealthStatus.Healthy, await SchemaHealthAsync(host));
    }

    private static async Task<string?> CheckAsync(HttpResponseMessage response, string name) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("checks").EnumerateArray()
        .Single(c => c.GetProperty("name").GetString() == name).GetProperty("status").GetString();
}
