using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// Whether a rooftop's channel has finished onboarding (Plan 4 Task 10, spec 7.7), for the sending gate (Task 6's
/// <c>IMessagingProviderResolver</c>: a channel that is not live is skipped with <c>channel-not-live</c>). Computed from the onboarding rows on
/// every call, never cached, through the caller's tenant context (the resolver already holds one per send).
/// </summary>
public interface IChannelLiveStatus
{
    /// <summary>
    /// Live means every step of each relevant track is Done (ruling R8), not just its last step.
    /// <list type="bullet">
    /// <item>SMS: the rooftop's whole <c>SmsRooftop</c> track, and the whole <c>SmsBrand</c> track of its brand unit. The brand unit is the
    /// rooftop's own once its <c>SmsBrand/business-profile</c> is Done (a separate EIN; <see cref="OnboardingService.IsOwnBrandUnit"/>),
    /// otherwise the group's.</item>
    /// <item>Email: the whole <c>EmailGroup</c> track; or the rooftop's whole <c>EmailRooftopDomain</c> track plus <c>EmailGroup/subuser</c>
    /// (the own domain is authenticated in the group's subuser).</item>
    /// <item>Any other channel: false.</item>
    /// </list>
    /// The context must be <paramref name="tenantId"/>'s (else <see cref="InvalidOperationException"/>); RLS keeps other tenants' rows out.
    /// </summary>
    Task<bool> IsLiveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct);
}

/// <inheritdoc />
public sealed class ChannelLiveStatus : IChannelLiveStatus
{
    /// <inheritdoc />
    public async Task<bool> IsLiveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the rooftop's tenant.");

        // One query for every row that can matter: the rooftop's rows and the group's (null rooftop) rows of the tenant.
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.TenantId == tenantId && (o.RooftopId == rooftopId || o.RooftopId == null))
            .ToListAsync(ct);

        var rooftopRows = rows.Where(o => o.RooftopId == rooftopId).ToList();

        bool Done(OnboardingTrack track, Guid? unit, string step) =>
            rows.Any(o => o.Track == track && o.RooftopId == unit && o.Step == step && o.Status == OnboardingStepStatus.Done);

        bool TrackDone(OnboardingTrack track, Guid? unit) => OnboardingSteps.For(track).All(step => Done(track, unit, step));

        switch (channel)
        {
            case ContactChannel.Sms:
                if (!TrackDone(OnboardingTrack.SmsRooftop, rooftopId))
                    return false;
                var ownBrand = OnboardingService.IsOwnBrandUnit(rooftopRows);
                return TrackDone(OnboardingTrack.SmsBrand, ownBrand ? rooftopId : null);
            case ContactChannel.Email:
                return TrackDone(OnboardingTrack.EmailGroup, null)
                    || (TrackDone(OnboardingTrack.EmailRooftopDomain, rooftopId) && Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser));
            default:
                return false;
        }
    }
}
