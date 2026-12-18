using System.Security.Cryptography;
using Aspire.Hosting.Dotnet;
using Aspire.Hosting.Publishing;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.AppHost;

/// <summary>
/// The local development database, prepared the way the test fixture prepares its own (<c>tests/DealerPlatform.Testing/SqlServerFixture.cs</c>):
/// <list type="number">
/// <item>the <c>migrator</c> resource migrates the database, seeds the demo data (<c>--seed-dev</c>) and, the first time only, creates one
/// platform operator (<c>--create-operator</c>, <see cref="OperatorEmail"/>, password from a generated parameter);</item>
/// <item>before <c>api</c> or <c>workers</c> starts, once the migrator has exited with 0, <see cref="EnsureLoginsAsync"/> creates (or re-passwords)
/// one SQL login per runtime role, each a database user in its role, exactly as the fixture does.</item>
/// </list>
/// Every password and key is an Aspire parameter generated on the first run and kept in the AppHost's Aspire secrets file on this machine; none is
/// committed. Nothing here runs outside the AppHost (<c>aspire run</c>, see the README).
/// </summary>
internal static class DevBootstrap
{
    public const string DatabaseName = "DealerPlatform";

    /// <summary>The development operator's sign-in (a reserved example domain: not a real address).</summary>
    public const string OperatorEmail = "operator@example.com";

    // MigratorCli's environment variables (src/DealerPlatform.Migrator/MigratorCli.cs); the AppHost does not load the Migrator assembly.
    public const string AdminConnectionVariable = "DEALERPLATFORM_ADMIN_CONNECTION";
    public const string AllowDevSeedVariable = "DEALERPLATFORM_ALLOW_DEV_SEED";
    public const string OperatorPasswordVariable = "DEALERPLATFORM_OPERATOR_PASSWORD";

    /// <summary>A runtime role's development login and its generated password.</summary>
    public sealed record SqlLogin(string Name, string Role, IResourceBuilder<ParameterResource> Password);

    /// <summary>The six runtime logins (the fixture's, with a <c>_dev</c> suffix), keyed by role.</summary>
    public static IReadOnlyDictionary<string, SqlLogin> AddLogins(IDistributedApplicationBuilder builder) =>
        new[] { "dp_app", "dp_identity", "dp_platform", "dp_relay", "dp_scheduler", "dp_killswitch" }
            .ToDictionary(role => role, role => new SqlLogin(role + "_dev", role, builder.AddParameter(
                role.Replace('_', '-') + "-password",
                // Letters and digits only: safe inside a SQL literal and a connection string; three character classes meet CHECK_POLICY.
                new GenerateParameterDefault { MinLength = 24, Special = false, MinLower = 2, MinUpper = 2, MinNumeric = 2 },
                secret: true, persist: true)));

    /// <summary>A generated password the Identity password policy accepts (12+ characters, every class).</summary>
    public static IResourceBuilder<ParameterResource> AddOperatorPassword(IDistributedApplicationBuilder builder) =>
        builder.AddParameter("operator-password",
            new GenerateParameterDefault { MinLength = 20, MinLower = 2, MinUpper = 2, MinNumeric = 2, MinSpecial = 2 },
            secret: true, persist: true);

    /// <summary>A generated base64 32-byte key (the local KEK's format, <c>Encryption:LocalKek</c>), kept between runs.</summary>
    public static IResourceBuilder<ParameterResource> AddKey(IDistributedApplicationBuilder builder, string name) =>
        builder.AddParameter(name, new RandomKeyParameterDefault(), secret: true, persist: true);

    /// <summary>A connection string to <see cref="DatabaseName"/> as <paramref name="login"/>, resolved when the resource starts.</summary>
    public static ReferenceExpression ConnectionString(IResourceBuilder<SqlServerServerResource> sql, SqlLogin login)
    {
        var endpoint = sql.Resource.PrimaryEndpoint;
        var expression = new ReferenceExpressionBuilder();
        expression.AppendLiteral("Server=");
        expression.Append($"{endpoint.Property(EndpointProperty.Host)},{endpoint.Property(EndpointProperty.Port)}");
        expression.AppendLiteral($";Database={DatabaseName};User ID={login.Name};Password=");
        expression.Append($"{login.Password}");
        expression.AppendLiteral(";TrustServerCertificate=true");
        return expression.Build();
    }

    /// <summary>
    /// The migrator's arguments: always <c>--seed-dev</c> and <c>--remove-plain-people</c> (local development only: a development database
    /// with people reaches people data encryption step (d) on its second run, once a run has completed step (c)); <c>--create-operator</c> only
    /// while no operator exists (a second one would fail the run). Runs when the migrator starts, after the database is ready.
    /// </summary>
    public static async Task AddMigratorArgumentsAsync(CommandLineArgsCallbackContext context, IResourceBuilder<SqlServerDatabaseResource> database)
    {
        if (!context.ExecutionContext.IsRunMode)
            return;
        try
        {
            var admin = await database.Resource.ConnectionStringExpression.GetValueAsync(context.CancellationToken)
                        ?? throw new InvalidOperationException("The database connection string is not available.");
            context.Args.Add("--seed-dev");
            context.Args.Add("--remove-plain-people");
            if (!await OperatorExistsAsync(admin, context.CancellationToken))
            {
                context.Args.Add("--create-operator");
                context.Args.Add(OperatorEmail);
            }
        }
        catch (Exception e) when (e is SqlException or InvalidOperationException)
        {
            Report(context.ExecutionContext.Services, context.Resource, e);
            throw;
        }
    }

    /// <summary>
    /// Runs before <paramref name="resource"/> starts: waits for the migrator to exit (0, or the start fails), then makes sure every login in
    /// <paramref name="logins"/> exists with its current password.
    /// </summary>
    public static IResourceBuilder<T> WithDevLogins<T>(this IResourceBuilder<T> resource, IResourceBuilder<DotnetProjectResource> migrator,
        IResourceBuilder<SqlServerDatabaseResource> database, IReadOnlyCollection<SqlLogin> logins) where T : IResource =>
        resource.OnBeforeResourceStarted(async (target, e, ct) =>
        {
            try
            {
                await PrepareLoginsAsync(e.Services, migrator, database, logins, ct);
            }
            catch (Exception failure) when (failure is SqlException or InvalidOperationException)
            {
                Report(e.Services, target, failure);
                throw;
            }
        });

    private static async Task PrepareLoginsAsync(IServiceProvider services, IResourceBuilder<DotnetProjectResource> migrator,
        IResourceBuilder<SqlServerDatabaseResource> database, IReadOnlyCollection<SqlLogin> logins, CancellationToken ct)
    {
        var notifications = services.GetRequiredService<ResourceNotificationService>();
        var finished = await notifications.WaitForResourceAsync(migrator.Resource.Name,
            r => KnownResourceStates.TerminalStates.Contains(r.Snapshot.State?.Text), ct);
        if (finished.Snapshot.ExitCode != 0)
            throw new InvalidOperationException($"'{migrator.Resource.Name}' did not complete (exit code {finished.Snapshot.ExitCode?.ToString() ?? "none"}).");

        var admin = await database.Resource.ConnectionStringExpression.GetValueAsync(ct)
                    ?? throw new InvalidOperationException("The database connection string is not available.");
        var passwords = new List<(SqlLogin Login, string Password)>();
        foreach (var login in logins)
            passwords.Add((login, await login.Password.Resource.GetValueAsync(ct)
                                  ?? throw new InvalidOperationException($"Parameter '{login.Password.Resource.Name}' has no value.")));
        await EnsureLoginsAsync(admin, passwords, ct);
    }

    /// <summary>
    /// Writes why a bootstrap step failed to the AppHost console and to the resource's log in the dashboard (otherwise the resource only shows
    /// FailedToStart). The messages name SQL errors or settings, never a password or connection string.
    /// </summary>
    private static void Report(IServiceProvider services, IResource resource, Exception failure)
    {
        const string Message = "Development bootstrap for '{Resource}' failed: {Reason}";
        services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(DevBootstrap).FullName!).LogError(Message, resource.Name, failure.Message);
        services.GetRequiredService<ResourceLoggerService>().GetLogger(resource).LogError(Message, resource.Name, failure.Message);
    }

    // api and workers start together: one at a time, so they never both try to create the same login.
    private static readonly SemaphoreSlim LoginsGate = new(1, 1);

    /// <summary>
    /// The fixture's CREATE LOGIN / CREATE USER / ALTER ROLE ADD MEMBER, made idempotent: an existing login gets the current password, an
    /// existing user is re-mapped to its login, and membership is added only when missing. The roles come from the migrations.
    /// </summary>
    public static async Task EnsureLoginsAsync(string adminConnectionString, IEnumerable<(SqlLogin Login, string Password)> logins, CancellationToken ct)
    {
        await LoginsGate.WaitAsync(ct);
        try
        {
            await using var connection = new SqlConnection(adminConnectionString);
            await connection.OpenAsync(ct);
            foreach (var (login, password) in logins)
            {
                // Identifiers are constants; the password is generated (letters and digits), quotes doubled anyway. Never logged.
                var literal = password.Replace("'", "''", StringComparison.Ordinal);
                await using var command = new SqlCommand($"""
                    IF SUSER_ID(N'{login.Name}') IS NULL
                        CREATE LOGIN [{login.Name}] WITH PASSWORD = N'{literal}', CHECK_POLICY = ON, DEFAULT_DATABASE = [{DatabaseName}];
                    ELSE
                        ALTER LOGIN [{login.Name}] WITH PASSWORD = N'{literal}';
                    IF DATABASE_PRINCIPAL_ID(N'{login.Name}') IS NULL
                        CREATE USER [{login.Name}] FOR LOGIN [{login.Name}];
                    ELSE
                        ALTER USER [{login.Name}] WITH LOGIN = [{login.Name}];
                    IF IS_ROLEMEMBER(N'{login.Role}', N'{login.Name}') = 0
                        ALTER ROLE [{login.Role}] ADD MEMBER [{login.Name}];
                    """, connection);
                await command.ExecuteNonQueryAsync(ct);
            }
        }
        finally
        {
            LoginsGate.Release();
        }
    }

    /// <summary>Whether a platform operator account exists (false before the first migration).</summary>
    private static async Task<bool> OperatorExistsAsync(string adminConnectionString, CancellationToken ct)
    {
        await using var connection = new SqlConnection(adminConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("""
            IF OBJECT_ID(N'[identity].[Account]', N'U') IS NULL
                SELECT CAST(0 AS bit);
            ELSE
                EXEC(N'SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM [identity].[Account] WHERE IsPlatformOperator = 1) THEN 1 ELSE 0 END AS bit)');
            """, connection);
        return (bool)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>32 random bytes, base64 (generated once, then kept in the Aspire secrets file by <c>persist: true</c>).</summary>
    private sealed class RandomKeyParameterDefault : ParameterDefault
    {
        public override string GetDefaultValue() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        public override void WriteToManifest(ManifestPublishingContext context) =>
            throw new NotSupportedException("The AppHost is for local development only; it is not published.");
    }
}
