using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// Host-level provider switches (Plan 4 Task 6, spec 7.2), read once from the host's configuration and environment.
/// </summary>
public sealed class MessagingProviderOptions
{
    /// <summary>The kill switch: <c>true</c> sends everything through the Logging providers, whatever the connections say.</summary>
    public const string ForceLoggingKey = "Crm:Messaging:ForceLogging";

    /// <summary>The environment name integration tests may use besides Development (as the API's <c>StartupValidation.TestEnvironment</c>).</summary>
    public const string TestEnvironment = "Test";

    /// <summary>
    /// <see cref="ForceLoggingKey"/>: every send resolves to the host's Logging providers with <see cref="ProviderConnectionContext.None"/>
    /// (a kill switch; the gate's entitlement, switch and liveness checks still apply). Default: true in Development, false elsewhere.
    /// </summary>
    public bool ForceLogging { get; init; }

    /// <summary>
    /// Whether a tenant with no <c>integration.ProviderConnection</c> rows at all for a channel sends through the Logging providers (with
    /// <see cref="ProviderConnectionContext.None"/>) instead of being blocked with <see cref="SendGateReasons.NoConnection"/>. True only in
    /// the Development and <see cref="TestEnvironment"/> environments; never in Production.
    /// </summary>
    public bool LoggingWithoutConnection { get; init; }

    /// <summary>Whether the host runs in the Development environment (the kill switch's startup warning is skipped there).</summary>
    public bool Development { get; init; }

    /// <summary>
    /// Reads <see cref="ForceLoggingKey"/> (unset: true in Development, false elsewhere) and the environment. No environment (a host without
    /// one) counts as Production.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="ForceLoggingKey"/> is set but is not <c>true</c> or <c>false</c> (the message names the setting, never its value).</exception>
    public static MessagingProviderOptions From(IConfiguration configuration, IHostEnvironment? environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var development = environment?.IsDevelopment() == true;
        var test = environment?.IsEnvironment(TestEnvironment) == true;
        return new MessagingProviderOptions
        {
            ForceLogging = ReadForceLogging(configuration) ?? development,
            LoggingWithoutConnection = development || test,
            Development = development,
        };
    }

    /// <summary>The value of <see cref="ForceLoggingKey"/>, or null when unset.</summary>
    /// <exception cref="InvalidOperationException">Set but not a boolean.</exception>
    internal static bool? ReadForceLogging(IConfiguration configuration)
    {
        var raw = configuration[ForceLoggingKey];
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!bool.TryParse(raw.Trim(), out var value))
            throw new InvalidOperationException($"Setting '{ForceLoggingKey}' must be true or false.");
        return value;
    }
}
