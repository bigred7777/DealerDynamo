using System.Globalization;
using DealerPlatform.Crm.Messaging.Sending;
using DealerPlatform.Crm.Onboarding;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The narrow third-party lead consent override (Plan 4 Task 8, spec 7.9): loads the facts <see cref="ConsentPolicy.Check"/> needs for one
/// <c>ThirdPartyLead</c> opt-in, on the caller's context (so a send sees them in its own transaction). Ids only; nothing is logged here.
/// </summary>
public static class ThirdPartyConsent
{
    /// <summary>The consent sources that count as an opt-out for the kill switch: a STOP keyword or phrase, or a provider-reported opt-out.</summary>
    public static readonly IReadOnlyList<string> OptOutSources =
        [InboundMessageService.SmsKeywordSource, InboundMessageService.SmsPhraseSource, MessageSender.ProviderOptOutSource];

    /// <summary>
    /// The override's facts for consent <paramref name="consentId"/> sent from <paramref name="rooftopId"/> at <paramref name="nowUtc"/>: the
    /// entitlement as resolved for the rooftop, the consent's evidence (disclosure, proof, lead source), whether that lead source is on the
    /// allowlist, and the legal names of the rooftop's own brand unit and of the group (their messaging business profiles), when configured.
    /// </summary>
    public static async Task<ThirdPartyConsentFacts> FactsAsync(
        PlatformDbContext db, Guid tenantId, Guid rooftopId, Guid consentId, DateTime nowUtc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var entitled = await EntitlementService.IsEnabledAsync(db, tenantId, rooftopId, EntitlementKeys.SmsAllowThirdPartyLeadConsent, nowUtc, ct);
        var evidence = await db.Set<ConsentEvidence>().AsNoTracking().Where(e => e.ConsentId == consentId)
            .Select(e => new { e.DisclosureText, e.IpAddress, e.CertificateRef, e.LeadSourceId }).SingleOrDefaultAsync(ct);
        var allowlisted = evidence is not null && await db.Set<ThirdPartyConsentSource>().AnyAsync(s => s.LeadSourceId == evidence.LeadSourceId, ct);
        var names = await (
                from p in db.Set<MessagingBusinessProfile>()
                join o in db.Set<MessagingOnboarding>() on p.OnboardingId equals o.Id
                where o.Track == OnboardingTrack.SmsBrand && o.Step == OnboardingSteps.BusinessProfile && (o.RooftopId == rooftopId || o.RooftopId == null)
                select p.LegalName)
            .ToListAsync(ct);
        return new ThirdPartyConsentFacts(entitled, allowlisted, evidence?.DisclosureText,
            evidence is not null && (!string.IsNullOrWhiteSpace(evidence.IpAddress) || !string.IsNullOrWhiteSpace(evidence.CertificateRef)), names);
    }
}

/// <summary>
/// The kill switch's thresholds (Plan 4 Task 8, spec 7.9 safeguard 5), section <c>Crm:ThirdPartyConsent</c>. Over the trailing
/// <see cref="Window"/> of sends that relied on third-party consent, the override ends when opt-outs ÷ sends is above
/// <see cref="MaxOptOutRate"/> or complaints ÷ sends is above <see cref="MaxComplaintRate"/>.
/// <para>
/// <b><see cref="ComplaintCodes"/></b> (ruling R12): the provider failure codes counted as carrier complaints. The default is Twilio's
/// <c>30007</c> (message filtered by the carrier as spam) and <c>21610</c> (the recipient has unsubscribed: replied STOP to the sender
/// before). They are compared with <c>crm.Message.ProviderFailureCode</c>, which the send outcome records; Task 9 maps the real provider
/// codes (status callbacks included) and may extend this list.
/// </para>
/// </summary>
public sealed class ThirdPartyConsentOptions
{
    public const string SectionName = "Crm:ThirdPartyConsent";

    public double MaxOptOutRate { get; set; } = 0.02;

    public double MaxComplaintRate { get; set; } = 0.003;

    public IReadOnlyList<string> ComplaintCodes { get; set; } = ["30007", "21610"];

    public TimeSpan Window { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How many times ending the entitlement is tried when a concurrent edit fails its precondition (then the run fails and is retried).</summary>
    public int MaxEndAttempts { get; set; } = 3;

    /// <summary>The options bound from <see cref="SectionName"/> (defaults when absent), validated.</summary>
    /// <exception cref="InvalidOperationException">A rate outside [0, 1], an empty window or attempts below 1; the message names the setting.</exception>
    public static ThirdPartyConsentOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection(SectionName);
        var options = new ThirdPartyConsentOptions();
        if (section[nameof(MaxOptOutRate)] is { } optOut)
            options.MaxOptOutRate = ParseRate(nameof(MaxOptOutRate), optOut);
        if (section[nameof(MaxComplaintRate)] is { } complaint)
            options.MaxComplaintRate = ParseRate(nameof(MaxComplaintRate), complaint);
        if (section.GetSection(nameof(ComplaintCodes)).GetChildren().Select(c => c.Value?.Trim()).Where(v => !string.IsNullOrEmpty(v)).ToList() is { Count: > 0 } codes)
            options.ComplaintCodes = codes!;
        if (section[nameof(Window)] is { } window)
            options.Window = TimeSpan.TryParse(window, CultureInfo.InvariantCulture, out var w) && w > TimeSpan.Zero
                ? w : throw Invalid(nameof(Window), "a positive time span (d.hh:mm:ss)");
        if (section[nameof(MaxEndAttempts)] is { } attempts)
            options.MaxEndAttempts = int.TryParse(attempts, NumberStyles.None, CultureInfo.InvariantCulture, out var a) && a >= 1
                ? a : throw Invalid(nameof(MaxEndAttempts), "a whole number of at least 1");
        return options;
    }

    private static double ParseRate(string name, string value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) && rate is >= 0 and <= 1
            ? rate : throw Invalid(name, "a number between 0 and 1");

    private static InvalidOperationException Invalid(string name, string what) =>
        new($"Setting '{SectionName}:{name}' must be {what}.");
}
