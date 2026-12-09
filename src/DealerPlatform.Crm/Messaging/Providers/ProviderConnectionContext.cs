using System.Text.Json;
using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// The provider connection a call runs on (Plan 4, spec 7.3): the tenant, the <c>integration.ProviderConnection</c> row, its provider, the
/// secret version (the key of the connection secret cache) and the connection's non-secret config. Never carries a credential: an adapter
/// fetches the secret for (<see cref="ConnectionId"/>, <see cref="SecretVersion"/>) itself. A minimal form for Task 2 (only
/// <c>LookupAsync</c> takes it); Task 6 adds it to the send methods and builds real connections. <see cref="ToString"/> prints the ids, the
/// provider and the version only, never the config.
/// </summary>
public sealed record ProviderConnectionContext(Guid TenantId, Guid ConnectionId, ProviderKind Provider, int SecretVersion, JsonElement Config)
{
    /// <summary>No connection: the host's configured (Logging) provider. What every caller passes until Task 6.</summary>
    public static ProviderConnectionContext None { get; } = new(Guid.Empty, Guid.Empty, ProviderKind.Logging, 0, default);

    /// <summary>
    /// Plan 5 Task 8: whose provider account the connection is (<c>integration.ProviderConnection.Ownership</c>; default
    /// <see cref="ConnectionOwnership.Platform"/>). It decides how an adapter reads the account from <see cref="Config"/>: a platform-owned
    /// Twilio connection names its subaccount (<c>subaccountSid</c>), a dealer-owned one the dealer's own account (<c>accountSid</c>).
    /// </summary>
    public ConnectionOwnership Ownership { get; init; }

    /// <summary>
    /// Plan 4 Task 9 (spec 7.4, carrier opt-out fallback): the config's <c>providerHandlesStopReply</c> (JSON <c>true</c>; anything else,
    /// or absent, is false). True while the provider still answers STOP itself (Twilio's default handling not disabled for the subaccount):
    /// the CRM then records the opt-out but sends no confirmation of its own, so the customer does not get two.
    /// </summary>
    public bool ProviderHandlesStopReply =>
        Config.ValueKind == JsonValueKind.Object && Config.TryGetProperty("providerHandlesStopReply", out var value) && value.ValueKind == JsonValueKind.True;

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("TenantId = ").Append(TenantId).Append(", ConnectionId = ").Append(ConnectionId)
            .Append(", Provider = ").Append(Provider).Append(", SecretVersion = ").Append(SecretVersion).Append(", Ownership = ").Append(Ownership);
        return true;
    }
}
