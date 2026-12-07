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
    /// SMS: the rooftop's <c>SmsRooftop/live</c> is Done and its brand unit's <c>SmsBrand/carrier-optout</c> is Done, the brand unit being the
    /// rooftop's own when it has any SmsBrand row (a separate EIN), otherwise the group's. Email: <c>EmailGroup/live</c> is Done, or the rooftop's
    /// <c>EmailRooftopDomain/live</c> is Done. Any other channel: false.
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
            .Select(o => new { o.Track, o.RooftopId, o.Step, o.Status })
            .ToListAsync(ct);

        bool Done(OnboardingTrack track, Guid? unit, string step) =>
            rows.Any(o => o.Track == track && o.RooftopId == unit && o.Step == step && o.Status == OnboardingStepStatus.Done);

        switch (channel)
        {
            case ContactChannel.Sms:
                if (!Done(OnboardingTrack.SmsRooftop, rooftopId, OnboardingSteps.Live))
                    return false;
                var ownBrand = rows.Any(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == rooftopId);
                return Done(OnboardingTrack.SmsBrand, ownBrand ? rooftopId : null, OnboardingSteps.CarrierOptOut);
            case ContactChannel.Email:
                return Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.Live)
                    || Done(OnboardingTrack.EmailRooftopDomain, rooftopId, OnboardingSteps.Live);
            default:
                return false;
        }
    }
}
