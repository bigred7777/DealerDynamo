using System.Globalization;

namespace DealerPlatform.Settings;

/// <summary>Every <c>platform.TenantEntitlement</c> key (Plan 4 Task 4, spec 7.5/7.9). Each constant has an <see cref="EntitlementCatalog"/> entry.</summary>
public static class EntitlementKeys
{
    public const string SmsIncluded = "sms.included";
    public const string EmailIncluded = "email.included";

    /// <summary>
    /// SMS segments per rooftop per period (Plan 4 Task 7, spec 7.6: a calendar month in the rooftop's zone). <b>0 with
    /// <see cref="SmsIncluded"/> = true means unlimited</b> (no allowance gate, no threshold alerts); a channel that is not included is
    /// blocked by the sending gate before any allowance applies.
    /// </summary>
    public const string SmsMonthlyAllowance = "sms.monthlyAllowance";

    /// <summary>
    /// Emails (one unit per message) per rooftop per period. <b>0 with <see cref="EmailIncluded"/> = true means unlimited</b>, as for
    /// <see cref="SmsMonthlyAllowance"/>.
    /// </summary>
    public const string EmailMonthlyAllowance = "email.monthlyAllowance";

    public const string SmsNumbersPerRooftop = "sms.numbersPerRooftop";

    /// <summary>
    /// When true, a rooftop at or over its allowance is also blocked for <c>Transactional</c> and <c>Conversational</c> messages (by
    /// default only <c>Automated</c> and <c>Marketing</c> are). System texts (STOP/HELP confirmations) are never blocked.
    /// </summary>
    public const string AllowanceBlockEssential = "allowance.blockEssential";
    public const string SmsSeparateSubaccount = "sms.separateSubaccount";
    public const string SmsCampaignPerRooftop = "sms.campaignPerRooftop";
    public const string SmsAllowThirdPartyLeadConsent = "sms.allowThirdPartyLeadConsent";

    /// <summary>
    /// Plan 5 Task 7: the dealer brings its own Twilio account (dealer-owned mode) instead of a platform-managed subaccount. Tenant level only.
    /// While true, SMS connections are created dealer-owned (their keys verified with Twilio before they are stored), the subaccount step is
    /// refused and the SMS allowance never blocks (usage is still metered and still alerts).
    /// </summary>
    public const string SmsDealerOwnedAccount = "sms.dealerOwnedAccount";

    /// <summary>Plan 5 Task 7: as <see cref="SmsDealerOwnedAccount"/>, for the dealer's own SendGrid account (the subuser step is refused). Tenant level only.</summary>
    public const string EmailDealerOwnedAccount = "email.dealerOwnedAccount";
}

public enum EntitlementType
{
    /// <summary><c>true</c> or <c>false</c> (stored lower-case).</summary>
    Bool,

    /// <summary>A whole number &gt;= 0 (stored invariant).</summary>
    Int,
}

/// <summary>
/// One entitlement key: its value type and the value that applies when no period covers an instant. <see cref="Supported"/> false (Plan 4 Task 12
/// fix round 1): the platform does not act on the key yet, so granting anything but <see cref="Default"/> is refused (409 <c>not-supported-yet</c>).
/// <see cref="TenantLevelOnly"/> (Plan 5 Task 7): the key applies to the whole tenant, so a grant with a rooftop is refused
/// (<see cref="EntitlementWriteResult.Invalid"/> on <c>rooftopId</c>).
/// </summary>
public sealed record EntitlementDefinition(string Key, EntitlementType Type, string Default, bool Supported = true, bool TenantLevelOnly = false);

/// <summary>The code catalog of entitlement keys and defaults (brief values). Entitlements are off / zero / one number unless a contract says otherwise.</summary>
public static class EntitlementCatalog
{
    private static readonly IReadOnlyList<EntitlementDefinition> Ordered =
    [
        new(EntitlementKeys.SmsIncluded, EntitlementType.Bool, "false"),
        new(EntitlementKeys.EmailIncluded, EntitlementType.Bool, "false"),
        new(EntitlementKeys.SmsMonthlyAllowance, EntitlementType.Int, "0"),
        new(EntitlementKeys.EmailMonthlyAllowance, EntitlementType.Int, "0"),
        new(EntitlementKeys.SmsNumbersPerRooftop, EntitlementType.Int, "1"),
        new(EntitlementKeys.AllowanceBlockEssential, EntitlementType.Bool, "false"),
        new(EntitlementKeys.SmsSeparateSubaccount, EntitlementType.Bool, "false"),
        // Deferred (Task 12 fix round 1): per-rooftop campaigns are not built, so the override cannot be granted yet.
        new(EntitlementKeys.SmsCampaignPerRooftop, EntitlementType.Bool, "false", Supported: false),
        new(EntitlementKeys.SmsAllowThirdPartyLeadConsent, EntitlementType.Bool, "false"),
        new(EntitlementKeys.SmsDealerOwnedAccount, EntitlementType.Bool, "false", TenantLevelOnly: true),
        new(EntitlementKeys.EmailDealerOwnedAccount, EntitlementType.Bool, "false", TenantLevelOnly: true),
    ];

    /// <summary>Every definition, by key (ordinal).</summary>
    public static IReadOnlyDictionary<string, EntitlementDefinition> All { get; } = Ordered.ToDictionary(d => d.Key, StringComparer.Ordinal);

    /// <summary>The definitions in catalog order.</summary>
    public static IReadOnlyList<EntitlementDefinition> Definitions => Ordered;

    /// <summary>The type check: returns an error message, or null with <paramref name="normalized"/> as stored.</summary>
    internal static string? Normalize(EntitlementDefinition definition, string? value, out string normalized)
    {
        normalized = value?.Trim() ?? "";
        switch (definition.Type)
        {
            case EntitlementType.Bool:
                if (!bool.TryParse(normalized, out var b))
                    return "Must be true or false.";
                normalized = b ? "true" : "false";
                return null;
            case EntitlementType.Int:
                if (!int.TryParse(normalized, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i < 0)
                    return "Must be a whole number, 0 or more.";
                normalized = i.ToString(CultureInfo.InvariantCulture);
                return null;
            default:
                throw new InvalidOperationException($"Unhandled entitlement type {definition.Type}.");
        }
    }
}

/// <summary>The outcome of <see cref="EntitlementService.GrantAsync"/>, <see cref="EntitlementService.ReplaceAsync"/> and <see cref="EntitlementService.EndAsync(Data.PlatformDbContext, Guid, DateTime, string, CancellationToken)"/>.</summary>
public abstract record EntitlementWriteResult
{
    private EntitlementWriteResult() { }

    /// <summary>Saved; <paramref name="RowVersion"/> is the row's new version (the ETag).</summary>
    public sealed record Ok(Guid EntitlementId, byte[] RowVersion) : EntitlementWriteResult;

    /// <summary>The key is not in <see cref="EntitlementCatalog"/>.</summary>
    public sealed record UnknownKey : EntitlementWriteResult;

    /// <summary>The period intersects another period of the same tenant, level (rooftop or tenant) and key (HTTP 409 <c>entitlement-overlap</c>).</summary>
    public sealed record Overlap : EntitlementWriteResult;

    /// <summary>A field is not acceptable. <paramref name="Field"/> is the request field (<c>value</c>, <c>effectiveTo</c>, <c>endAt</c>, <c>contractRef</c>, <c>reason</c>, <c>rooftopId</c>).</summary>
    public sealed record Invalid(string Field, string Message) : EntitlementWriteResult;

    /// <summary>The rooftop does not exist in the tenant.</summary>
    public sealed record RooftopNotFound : EntitlementWriteResult;

    /// <summary>
    /// The key is not <see cref="EntitlementDefinition.Supported"/> and the value is not its default (HTTP 409 <c>not-supported-yet</c>;
    /// <see cref="EntitlementService.ReplaceAsync"/>; a grant checks this in its endpoint).
    /// </summary>
    public sealed record NotSupported(string Key) : EntitlementWriteResult;

    /// <summary>
    /// A scheduled period was cancelled (<see cref="EntitlementService.CancelScheduledAsync"/>): <paramref name="EntitlementId"/> now ends at its
    /// start; <paramref name="ExtendedId"/> is the earlier period of the same key and level that was extended over it, or null when none ended there.
    /// </summary>
    public sealed record Cancelled(Guid EntitlementId, Guid? ExtendedId) : EntitlementWriteResult;

    /// <summary>The entitlement does not exist in the tenant.</summary>
    public sealed record NotFound : EntitlementWriteResult;

    /// <summary>A checked end without the caller's row version (HTTP 428).</summary>
    public sealed record PreconditionRequired : EntitlementWriteResult;

    /// <summary>The caller's row version is not the row's, or the row changed meanwhile (HTTP 412).</summary>
    public sealed record PreconditionFailed : EntitlementWriteResult;
}
