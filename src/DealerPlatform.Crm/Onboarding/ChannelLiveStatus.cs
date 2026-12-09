using DealerPlatform.Crm.Messaging.Providers;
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
    /// and <c>EmailGroup/subdomain</c> (the own domain is authenticated in the group's subuser, and the signed event webhook, which brings
    /// unsubscribes, spam reports and bounces back, is configured by the subdomain step: Task 13 fix round 1, I1); or (Plan 4 Task 13) the
    /// group's whole <c>EmailGroupDomain</c> track plus <c>EmailGroup/subuser</c> and <c>EmailGroup/subdomain</c>. Plan 5 Task 9: for a
    /// dealer-owned email account only these own-domain forms count (the whole <c>EmailGroup</c> track alone does not).</item>
    /// <item>Any other channel: false.</item>
    /// </list>
    /// The context must be <paramref name="tenantId"/>'s (else <see cref="InvalidOperationException"/>); RLS keeps other tenants' rows out.
    /// </summary>
    Task<bool> IsLiveAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, ContactChannel channel, CancellationToken ct);

    /// <summary>
    /// Plan 4 Task 12: whether the rooftop's onboarding test text may go out before SMS is live: every step before <c>test-send</c> is Done (the
    /// whole <c>SmsBrand</c> track of its brand unit and the rooftop's <c>number</c>) and <paramref name="messageId"/> is the rooftop's
    /// <c>SmsRooftop/test-send</c> step's ProviderRef while that step is InProgress or WaitingOnProvider. Only an operator's <c>test-send</c>
    /// action sets that, so exactly that one message passes.
    /// </summary>
    Task<bool> IsOnboardingTestSendAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, Guid messageId, CancellationToken ct);

    /// <summary>
    /// Plan 4 Task 13: whether the group's onboarding test email may go out before email is live: <c>EmailGroup/subuser</c> and
    /// <c>EmailGroup/subdomain</c> are Done and <paramref name="messageId"/> is the group's <c>EmailGroup/test-send</c> step's ProviderRef while
    /// that step is InProgress or WaitingOnProvider. Only an operator's email <c>test-send</c> action sets that, so exactly that one message passes.
    /// </summary>
    Task<bool> IsOnboardingEmailTestSendAsync(PlatformDbContext db, Guid tenantId, Guid messageId, CancellationToken ct);
}

/// <summary>
/// The email and SMS live checks of <see cref="IChannelLiveStatus"/>.
/// <para>
/// Plan 5 Task 9 (review fix round 1): in dealer-owned email mode (<see cref="ProviderConnectionService.IsDealerOwnedEmailAsync"/>) a rooftop is
/// live only when all hold: (a) the group's connect steps (<c>EmailGroup/subuser</c>, <c>/subdomain</c>) are Done <b>and</b> carry the adopted
/// marker (Done steps left from managed mode never count); (b) the rooftop has an own-domain sender: its own <c>EmailRooftopDomain</c> track
/// Done, or the group's <c>EmailGroupDomain</c> (which covers every rooftop); (c) <c>EmailGroup/test-send</c> is Done; (d) <c>EmailGroup/live</c>
/// is Done (the operator's sign-off). Its onboarding test email likewise needs (a). Managed mode is unchanged.
/// </para>
/// </summary>
public sealed class ChannelLiveStatus(TimeProvider? time = null) : IChannelLiveStatus
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private Task<bool> DealerOwnedEmailAsync(PlatformDbContext db, Guid tenantId, CancellationToken ct) =>
        ProviderConnectionService.IsDealerOwnedEmailAsync(db, tenantId, DealerPlatform.Settings.EntitlementService.ToUtc(_time.GetUtcNow().UtcDateTime), ct);

    /// <summary>(a): the group's connect steps Done and marked adopted (by connecting the dealer's own account, not left from managed mode).</summary>
    private static bool Connected(IEnumerable<MessagingOnboarding> rows) =>
        new[] { OnboardingSteps.Subuser, OnboardingSteps.Subdomain }.All(step => rows.Any(o => o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null
            && o.Step == step && o.Status == OnboardingStepStatus.Done && OnboardingService.IsAdopted(o.ConfigJson)));
    /// <inheritdoc />
    public async Task<bool> IsOnboardingTestSendAsync(PlatformDbContext db, Guid tenantId, Guid rooftopId, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the rooftop's tenant.");
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.TenantId == tenantId && (o.RooftopId == rooftopId || o.RooftopId == null))
            .ToListAsync(ct);
        var reference = messageId.ToString("D");
        if (!rows.Any(o => o.Track == OnboardingTrack.SmsRooftop && o.RooftopId == rooftopId && o.Step == OnboardingSteps.TestSend
                           && o.Status is OnboardingStepStatus.InProgress or OnboardingStepStatus.WaitingOnProvider && o.ProviderRef == reference))
            return false;
        if (!rows.Any(o => o.Track == OnboardingTrack.SmsRooftop && o.RooftopId == rooftopId && o.Step == OnboardingSteps.Number && o.Status == OnboardingStepStatus.Done))
            return false;
        Guid? unit = OnboardingService.IsOwnBrandUnit(rows.Where(o => o.RooftopId == rooftopId)) ? rooftopId : null;
        return OnboardingSteps.For(OnboardingTrack.SmsBrand).All(step =>
            rows.Any(o => o.Track == OnboardingTrack.SmsBrand && o.RooftopId == unit && o.Step == step && o.Status == OnboardingStepStatus.Done));
    }

    /// <inheritdoc />
    public async Task<bool> IsOnboardingEmailTestSendAsync(PlatformDbContext db, Guid tenantId, Guid messageId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (db.Tenant.TenantId != tenantId)
            throw new InvalidOperationException("The context's tenant is not the rooftop's tenant.");
        var rows = await db.Set<MessagingOnboarding>().AsNoTracking()
            .Where(o => o.TenantId == tenantId && o.Track == OnboardingTrack.EmailGroup && o.RooftopId == null).ToListAsync(ct);
        var reference = messageId.ToString("D");
        return rows.Any(o => o.Step == OnboardingSteps.TestSend && o.Status is OnboardingStepStatus.InProgress or OnboardingStepStatus.WaitingOnProvider
                             && o.ProviderRef == reference)
               && rows.Any(o => o.Step == OnboardingSteps.Subuser && o.Status == OnboardingStepStatus.Done)
               && rows.Any(o => o.Step == OnboardingSteps.Subdomain && o.Status == OnboardingStepStatus.Done)
               // Plan 5 Task 9: in dealer-owned mode the connect steps must be the adopted ones.
               && (!await DealerOwnedEmailAsync(db, tenantId, ct) || Connected(rows));
    }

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
                var ownDomain = TrackDone(OnboardingTrack.EmailRooftopDomain, rooftopId) || TrackDone(OnboardingTrack.EmailGroupDomain, null);
                // Plan 5 Task 9 (review fix round 1): dealer-owned email needs (a) the adopted connect steps, (b) an own-domain sender for this
                // rooftop, (c) the test email delivered and (d) the operator's sign-off. Managed mode is unchanged.
                if (await DealerOwnedEmailAsync(db, tenantId, ct))
                    return Connected(rows) && ownDomain
                           && Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.TestSend) && Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.Live);
                return TrackDone(OnboardingTrack.EmailGroup, null)
                    || (ownDomain && Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.Subuser) && Done(OnboardingTrack.EmailGroup, null, OnboardingSteps.Subdomain));
            default:
                return false;
        }
    }

}
