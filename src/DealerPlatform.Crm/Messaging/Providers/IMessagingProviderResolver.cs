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
    /// <see cref="ProviderResolution.Blocked"/> with the first failing check: tenant status (Plan 5 Task 3: Suspended or Closed →
    /// <c>tenant-inactive</c>), entitlement, dealer switch, connection, liveness.
    /// </summary>
    Task<ProviderResolution> ResolveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct) =>
        ResolveAsync(db, tenantId, rooftopId, channel, systemText: false, ct);

    /// <summary>
    /// As <see cref="ResolveAsync(PlatformDbContext, Guid, Guid, ContactChannel, CancellationToken)"/>; with <paramref name="systemText"/>
    /// (STOP confirmations and HELP replies, a compliance floor: spec 7.9, fix round 1 I1) neither the tenant status (<c>tenant-inactive</c>,
    /// Plan 5 Task 3) nor the dealer switch (<c>channel-disabled</c>) is checked. The entitlement, the connection and liveness still are.
    /// </summary>
    /// <exception cref="MessagingProviderConfigurationException">A host misconfiguration (no adapter for the connection's provider, a missing platform setting).</exception>
    Task<ProviderResolution> ResolveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, bool systemText, CancellationToken ct) =>
        ResolveAsync(db, tenantId, rooftopId, channel, systemText, null, ct);

    /// <summary>
    /// As <see cref="ResolveAsync(PlatformDbContext, Guid, Guid, ContactChannel, bool, CancellationToken)"/>. Plan 4 Task 12: with
    /// <paramref name="onboardingTestMessageId"/> (an SMS message being claimed), liveness also passes when that message is the rooftop's onboarding
    /// test text (<see cref="Onboarding.IChannelLiveStatus.IsOnboardingTestSendAsync"/>); Task 13: for an email being claimed, when it is the
    /// group's onboarding test email (<see cref="Onboarding.IChannelLiveStatus.IsOnboardingEmailTestSendAsync"/>). Every other check is unchanged.
    /// </summary>
    Task<ProviderResolution> ResolveAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, bool systemText, Guid? onboardingTestMessageId, CancellationToken ct);
}
