using DealerPlatform.Identity;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// The API's two SQL logins: <c>ConnectionStrings:App</c> (dp_app, RLS applies) and <c>ConnectionStrings:Identity</c> (dp_identity,
/// schema <c>identity</c> only). Secrets: they come from environment variables or user secrets, never from committed config.
/// </summary>
public sealed record ApiConnectionStrings(string App, string Identity)
{
    public const string AppName = "App";

    public static ApiConnectionStrings From(IConfiguration configuration) =>
        new(Require(configuration, AppName), Require(configuration, IdentitySetup.ConnectionStringName));

    // The message names the setting, never a value.
    private static string Require(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is required (environment variable ConnectionStrings__{name} or user secrets).");
}
