using DealerPlatform.Identity;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// The API's three SQL logins: <c>ConnectionStrings:App</c> (dp_app, RLS applies), <c>ConnectionStrings:Identity</c> (dp_identity,
/// schema <c>identity</c> only) and <c>ConnectionStrings:Platform</c> (dp_platform: the operator console and impersonated requests;
/// a member of dp_app plus the privileged platform procedures and the cross-tenant list of tenants). Secrets: they come from
/// environment variables or user secrets, never from committed config.
/// <para>
/// Optional <c>ConnectionStrings:Reporting</c> (Plan 3 Task 17): dashboards and reports read through it when set. It must use the same
/// dp_app login as <c>App</c> (RLS applies); <c>ApplicationIntent=ReadOnly</c> is forced on, so an availability group routes it to a
/// readable secondary. Unset or empty: <see cref="Reporting"/> is null and reports read through <c>App</c>.
/// </para>
/// </summary>
public sealed record ApiConnectionStrings(string App, string Identity, string Platform)
{
    public const string AppName = "App";

    public const string PlatformName = "Platform";

    public const string ReportingName = "Reporting";

    /// <summary><c>ConnectionStrings:Reporting</c> with <c>ApplicationIntent=ReadOnly</c>; null when not configured.</summary>
    public string? Reporting { get; init; }

    /// <summary>What the reporting context connects with: <see cref="Reporting"/> when configured, else <see cref="App"/>.</summary>
    public string ReportingOrApp => Reporting ?? App;

    public static ApiConnectionStrings From(IConfiguration configuration) =>
        new(Require(configuration, AppName), Require(configuration, IdentitySetup.ConnectionStringName), Require(configuration, PlatformName))
        {
            Reporting = configuration.GetConnectionString(ReportingName) is { Length: > 0 } reporting ? ReadOnlyIntent(reporting) : null,
        };

    // A malformed value throws ArgumentException from the builder, whose message names the keyword, never the value.
    private static string ReadOnlyIntent(string connectionString) =>
        new SqlConnectionStringBuilder(connectionString) { ApplicationIntent = ApplicationIntent.ReadOnly }.ConnectionString;

    // The message names the setting, never a value.
    private static string Require(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is required (environment variable ConnectionStrings__{name} or user secrets).");
}
