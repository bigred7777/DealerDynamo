using DealerPlatform.Data.Platform;

namespace DealerPlatform.Crm.Onboarding;

/// <summary>
/// The 10DLC campaign's opt-in description (Plan 4 Task 12, spec 7.7, U-P4-7): it describes <b>the dealer's own consent capture only</b>, because
/// carriers reject campaigns whose consent came from third-party leads. Only when the brand unit's <c>sms.allowThirdPartyLeadConsent</c> override
/// is effective (spec 7.9 safeguard 3, "campaign registration that tells the truth") does it add the allowlisted lead sources' flow, naming each
/// source. Pure; the caller loads the brand name and the allowlist. The text names the brand (the dealer group or the separately registered
/// store, U-P4-6), never a person.
/// </summary>
public static class CampaignRegistrationText
{
    /// <summary>Longest opt-in description accepted (Twilio's <c>MessageFlow</c> limit).</summary>
    public const int MaxLength = 2048;

    /// <summary>The sentence that introduces the third-party flow; absent unless the override is effective.</summary>
    public const string ThirdPartyMarker = "consent captured on its behalf by these lead providers";

    /// <summary>
    /// The description for the brand unit of <paramref name="tenant"/> (null <paramref name="rooftop"/>: the group) or of a separately registered
    /// <paramref name="rooftop"/>. <paramref name="thirdPartySources"/>: the allowlisted lead sources' names, passed only when the override is
    /// effective for the unit; null or empty leaves the third-party flow out.
    /// </summary>
    public static string Build(Tenant tenant, Rooftop? rooftop, IReadOnlyList<string>? thirdPartySources = null)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return Build(rooftop?.Name is { Length: > 0 } store ? store : tenant.Name, thirdPartySources);
    }

    /// <summary>The description for a brand named <paramref name="brand"/>; see <see cref="Build(Tenant, Rooftop?, IReadOnlyList{string}?)"/>.</summary>
    public static string Build(string brand, IReadOnlyList<string>? thirdPartySources = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(brand);
        brand = brand.Trim();
        var text = $"{brand} collects SMS consent directly from its own customers: on {brand}'s website forms, where the customer enters a mobile "
                   + $"number and ticks an unticked box next to the disclosure \"I agree to receive text messages from {brand}. Message frequency "
                   + "varies. Msg & data rates may apply. Reply STOP to opt out, HELP for help.\"; in person at the dealership, on a signed consent form "
                   + "carrying the same disclosure; or when the customer texts START to the dealership's number. "
                   + $"{brand} does not buy, rent or share phone numbers, and consent is never a condition of purchase. "
                   + "Every message identifies the dealership; customers can reply STOP to opt out and HELP for help at any time.";
        var sources = thirdPartySources?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.Ordinal)
            .OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (sources is { Count: > 0 })
            text += $" In addition, {brand} accepts {ThirdPartyMarker}, only where the consumer agreed to receive texts from {brand} by name and "
                    + "proof of that consent (the disclosure shown, a timestamp, and an IP address or consent certificate) is kept for each contact: "
                    + string.Join(", ", sources) + ".";
        return text.Length > MaxLength ? text[..MaxLength] : text;
    }
}
