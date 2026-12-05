using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers' SQL logins, under the API's configuration keys: <c>ConnectionStrings:App</c> (dp_app, RLS applies: consumers run as
/// the message's tenant) and <c>ConnectionStrings:Relay</c> (dp_relay: the outbox relay reads every tenant's outbox and may update
/// only DispatchedAt/Attempts). Secrets: environment variables or user secrets, never committed config.
/// </summary>
public sealed record WorkersConnectionStrings(string App, string Relay)
{
    public const string AppName = "App";

    public const string RelayName = "Relay";

    public static WorkersConnectionStrings From(IConfiguration configuration) => new(Require(configuration, AppName), Require(configuration, RelayName));

    // The message names the setting, never a value.
    private static string Require(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is required (environment variable ConnectionStrings__{name} or user secrets).");
}
