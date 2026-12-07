using DealerPlatform.Data;
using DealerPlatform.Data.Crm;

namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// The sending gate and provider resolution (Plan 4 Task 6, spec 7.2/7.7). Every send (staff, cadence, process step, reminder, campaign and
/// system text) asks it at claim time. See <see cref="MessagingProviderResolver"/> for the rules.
/// </summary>
public interface IMessagingProviderResolver
{
    /// <summary>
    /// Resolves the provider, connection and sender for <paramref name="channel"/> (Sms or Email) at <paramref name="rooftopId"/>, reading
    /// through <paramref name="db"/> (bound to <paramref name="tenantId"/>; it may carry the caller's open transaction). Returns
    /// <see cref="ProviderResolution.Blocked"/> with the first failing check: entitlement, dealer switch, connection, liveness.
    /// </summary>
    Task<ProviderResolution> ResolveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct);
}
