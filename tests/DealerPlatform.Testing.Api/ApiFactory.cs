using DealerPlatform.Api.Hosting;
using DealerPlatform.Identity;
using DealerPlatform.Security.Encryption;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Testing.Api;

/// <summary>
/// The real API host over the fixture containers (SQL logins dp_app_test / dp_identity_test / dp_platform_test, Redis) with the run's
/// test KEK (shared with <see cref="IdentityTestHost"/>: the Data Protection key ring in the shared database is wrapped with it).
/// Test doubles: a shiftable clock, a capturing email sender and a capturing logger. Each factory gets its own Redis environment
/// prefix, so caches and rate-limit buckets never leak between tests. Clients use https://localhost so the <c>__Host-</c>
/// (Secure) cookies are stored and sent by the client's cookie container.
/// </summary>
public sealed class ApiFactory(PlatformFixture platform) : WebApplicationFactory<ApiEntryPoint>
{
    public ShiftableTimeProvider Time { get; } = new();

    public CapturingAccountEmailSender Emails { get; } = new();

    public CapturingLoggerProvider Logs { get; } = new();

    /// <summary>Runs right after a transaction commits, before SaveChanges returns (simulates a request aborted after commit).</summary>
    public CommitHook CommitHook { get; } = new();

    public string RedisEnvironment { get; } = "t" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// Chat plan Task 2: extra test services, registered after the factory's own (so a registration here replaces the host's), for a test class
    /// that needs a test double the other classes do not (for example a recording <c>IChatNudges</c>). Set before the first client is created.
    /// </summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>The test host's <c>Crm:Webhooks:SigningKey</c> (HMAC key of <c>X-DP-Signature</c>); test-only, never a real secret.</summary>
    public const string WebhookSigningKey = "test-only-webhook-signing-key-0123456789abcdef";

    /// <summary>The test host's <c>Crm:Unsubscribe:SigningKey</c> (HMAC key of unsubscribe tokens, Task 16); test-only, never a real secret.</summary>
    public const string UnsubscribeSigningKey = "test-only-unsubscribe-signing-key-0123456789abcdef";

    /// <summary>The test host's <c>Crm:Unsubscribe:PublicBaseUrl</c> (not a secret; the committed default lives only in appsettings.Development.json).</summary>
    public const string UnsubscribePublicBaseUrl = "https://links.dealer.example";

    /// <summary>The test host's <c>Webhooks:PublicBaseUrl</c> (Plan 4 Task 9: the origin Twilio callback URLs and signatures use; not a secret).</summary>
    public const string WebhooksPublicBaseUrl = "https://hooks.dealer.example";

    /// <summary>The test host's <c>SendGrid:ParentApiKey</c> (Plan 4 Task 11: suppression sync <c>on-behalf-of</c> a subuser); obviously fake.</summary>
    public const string SendGridParentApiKey = "fake-sendgrid-parent-key-0000";

    /// <summary>
    /// Plan 6 Task 1: the test host's web root, an empty directory outside the repository (the host creates it), so API tests never see a
    /// local build of the web app in <c>src/DealerPlatform.Api/wwwroot</c>: without a build every path answers as the API alone does.
    /// Tests of the web app's hosting override it with their own temporary web root.
    /// </summary>
    public static readonly string EmptyWebRoot = Path.Combine(Path.GetTempPath(), "dp-test-empty-webroot");

    /// <summary>A static web assets manifest path that never exists (see <see cref="ConfigureWebHost"/>).</summary>
    private static readonly string NoStaticWebAssetsManifest = Path.Combine(EmptyWebRoot, "no-static-web-assets.runtime.json");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(IdentityTestHost.EnvironmentName);
        builder.UseWebRoot(EmptyWebRoot);
        // The host runs in Development, where ASP.NET Core layers the API project's static web assets manifest over the web root. Once a
        // build of the web app sits in src/DealerPlatform.Api/wwwroot at `dotnet build` time, that manifest lists it (and goes stale if the
        // folder is deleted), so tests would see the real build instead of their own web root. A manifest path that does not exist makes the
        // loader skip it: the configured web root is the only one. Test-only; production and publish are unchanged.
        builder.UseSetting(WebHostDefaults.StaticWebAssetsKey, NoStaticWebAssetsManifest);
        builder.UseSetting("ConnectionStrings:App", platform.Sql.AppConnectionString);
        builder.UseSetting("ConnectionStrings:Platform", platform.Sql.PlatformConnectionString);
        builder.UseSetting("ConnectionStrings:" + IdentitySetup.ConnectionStringName, platform.Sql.IdentityConnectionString);
        builder.UseSetting("Redis:ConnectionString", platform.Redis.ConnectionString);
        builder.UseSetting("Redis:Environment", RedisEnvironment);
        // Test-only (R22): the containers share a small CI host; production keeps RedisOptions' 500 ms.
        builder.UseSetting("Redis:SyncTimeout", RedisFixture.CommandTimeout.ToString("c"));
        builder.UseSetting("Redis:AsyncTimeout", RedisFixture.CommandTimeout.ToString("c"));
        builder.UseSetting(LocalKeyEncryptionKeyProvider.ConfigurationKey, IdentityTestHost.Kek);
        // Every test client shares one (null) remote address. Only failures count per IP (ruling R17); the ceiling is raised so
        // tests that fail on purpose never meet it, and AuthTests exercise it with a small one.
        builder.UseSetting("Account:RateLimit:PerIpFailureLimit", "100000");
        builder.UseSetting("Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command", "Information");
        builder.UseSetting("Crm:Webhooks:SigningKey", WebhookSigningKey);
        builder.UseSetting("Crm:Unsubscribe:SigningKey", UnsubscribeSigningKey);
        builder.UseSetting("Crm:Unsubscribe:PublicBaseUrl", UnsubscribePublicBaseUrl);
        builder.UseSetting("Webhooks:PublicBaseUrl", WebhooksPublicBaseUrl);
        builder.UseSetting("SendGrid:ParentApiKey", SendGridParentApiKey);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton<IAccountEmailSender>(Emails);
            services.AddSingleton<ILoggerProvider>(Logs);
            services.AddTransient<IStartupFilter, TestEndpointsStartupFilter>();
            services.AddTransient<IStartupFilter, EarlyDbContextStartupFilter>();
            services.AddSingleton(CommitHook);
            services.ConfigureDbContext<DealerPlatform.Data.PlatformDbContext>(o => o.AddInterceptors(CommitHook));
            ConfigureServices?.Invoke(services);
        });
    }

    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });
}

public sealed class CommitHook : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
{
    public Action? OnCommitted { get; set; }

    public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
        Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        OnCommitted?.Invoke();
        return Task.CompletedTask;
    }
}
