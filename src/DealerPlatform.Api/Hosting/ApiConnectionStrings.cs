using DealerPlatform.Identity;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// The API's three SQL logins: <c>ConnectionStrings:App</c> (dp_app, RLS applies), <c>ConnectionStrings:Identity</c> (dp_identity,
/// schema <c>identity</c> only) and <c>ConnectionStrings:Platform</c> (dp_platform: the operator console and impersonated requests;
/// a member of dp_app plus the privileged platform procedures and the cross-tenant list of tenants). Secrets: they come from
/// environment variables or user secrets, never from committed config.
/// </summary>
public sealed record ApiConnectionStrings(string App, string Identity, string Platform)
{
    public const string AppName = "App";

    public const string PlatformName = "Platform";

    public static ApiConnectionStrings From(IConfiguration configuration) =>
        new(Require(configuration, AppName), Require(configuration, IdentitySetup.ConnectionStringName), Require(configuration, PlatformName));

    // The message names the setting, never a value.
    private static string Require(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is required (environment variable ConnectionStrings__{name} or user secrets).");
}
