using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Workers;

/// <summary>
/// The Workers' SQL logins, under the API's configuration keys: <c>ConnectionStrings:App</c> (dp_app, RLS applies: consumers run as
/// the message's tenant) and <c>ConnectionStrings:Relay</c> (dp_relay: the outbox relay reads every tenant's outbox and may update
/// only DispatchedAt/Attempts) are required in every environment. <c>ConnectionStrings:Scheduler</c> (dp_scheduler: the job scheduler
/// claims, completes and fails every tenant's jobs through three procedures, nothing else) is optional here: without it the scheduler
/// does not run, which only Development and Test allow (<see cref="WorkersStartupValidation"/>). <c>ConnectionStrings:KillSwitch</c>
/// (dp_killswitch, Plan 4 Task 8: dp_app plus UPDATE of an entitlement's end, nothing more) is optional in the same way: the third-party
/// consent kill switch ends entitlements on it, and without it that job fails (and is retried) instead. The Workers hold no dp_platform login. Secrets: environment variables or user secrets, never committed config.
/// </summary>
public sealed record WorkersConnectionStrings(string App, string Relay, string? Scheduler, string? KillSwitch = null)
{
    public const string AppName = "App";

    public const string RelayName = "Relay";

    public const string SchedulerName = "Scheduler";

    public const string KillSwitchName = "KillSwitch";

    public static WorkersConnectionStrings From(IConfiguration configuration) => new(
        Require(configuration, AppName), Require(configuration, RelayName), Optional(configuration, SchedulerName), Optional(configuration, KillSwitchName));

    private static string? Optional(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;

    // The message names the setting, never a value.
    private static string Require(IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is required (environment variable ConnectionStrings__{name} or user secrets).");
}
