using DealerPlatform.Data.Integration;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// The ordered step names of each onboarding track (Plan 4 Task 10, spec 7.7). The strings are stored in
/// <c>integration.MessagingOnboarding.Step</c> and used in the ops URLs, so they never change.
/// </summary>
public static class OnboardingSteps
{
    public const string BusinessProfile = "business-profile";
    public const string Brand = "brand";
    public const string Campaign = "campaign";
    public const string MessagingService = "messaging-service";
    public const string CarrierOptOut = "carrier-optout";

    public const string Number = "number";
    public const string TestSend = "test-send";
    public const string Live = "live";

    public const string Subuser = "subuser";
    public const string Subdomain = "subdomain";

    public const string DomainRequested = "domain-requested";
    public const string DomainVerified = "domain-verified";

    private static readonly IReadOnlyDictionary<OnboardingTrack, IReadOnlyList<string>> Steps = new Dictionary<OnboardingTrack, IReadOnlyList<string>>
    {
        [OnboardingTrack.SmsBrand] = [BusinessProfile, Brand, Campaign, MessagingService, CarrierOptOut],
        [OnboardingTrack.SmsRooftop] = [Number, TestSend, Live],
        [OnboardingTrack.EmailGroup] = [Subuser, Subdomain, TestSend, Live],
        [OnboardingTrack.EmailRooftopDomain] = [DomainRequested, DomainVerified, Live],
        // Plan 4 Task 13: the group's own domain (spec 7.7: "per group or per rooftop").
        [OnboardingTrack.EmailGroupDomain] = [DomainRequested, DomainVerified, Live],
    };

    /// <summary>The track's steps, in order.</summary>
    public static IReadOnlyList<string> For(OnboardingTrack track) =>
        Steps.TryGetValue(track, out var steps) ? steps : throw new ArgumentOutOfRangeException(nameof(track), track, "Unknown onboarding track.");

    /// <summary>The step's position in its track, or -1 when the track has no such step (exact, case-sensitive match).</summary>
    public static int IndexOf(OnboardingTrack track, string? step) => step is null ? -1 : For(track).ToList().IndexOf(step);

    /// <summary>
    /// Whether the track's unit is a rooftop: <see cref="OnboardingTrack.SmsRooftop"/> and <see cref="OnboardingTrack.EmailRooftopDomain"/> need a
    /// rooftop id, <see cref="OnboardingTrack.EmailGroup"/> and <see cref="OnboardingTrack.EmailGroupDomain"/> refuse one, <see cref="OnboardingTrack.SmsBrand"/> takes either (null is the group's
    /// brand unit; a rooftop id makes that rooftop a separate-EIN brand unit). Null means "either".
    /// </summary>
    public static bool? NeedsRooftop(OnboardingTrack track) => track switch
    {
        OnboardingTrack.SmsRooftop or OnboardingTrack.EmailRooftopDomain => true,
        OnboardingTrack.EmailGroup or OnboardingTrack.EmailGroupDomain => false,
        _ => null,
    };
}
