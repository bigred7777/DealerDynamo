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

    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("TenantId = ").Append(TenantId).Append(", ConnectionId = ").Append(ConnectionId)
            .Append(", Provider = ").Append(Provider).Append(", SecretVersion = ").Append(SecretVersion);
        return true;
    }
}
