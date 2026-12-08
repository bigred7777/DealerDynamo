using System.Globalization;
using System.Text.RegularExpressions;

namespace DealerPlatform.Settings;

/// <summary>
/// The code catalog of every configurable property (spec 7.5, 7.9). Built once, at type initialisation; <see cref="Create"/> refuses a
/// key that looks like a secret (<c>(?i)(secret|token|password|api[_-]?key|credential|private[_-]?key)</c>) or a duplicate key, so a bad entry fails the first touch of
/// the catalog (the hosts touch it at startup through <see cref="SettingsServiceCollectionExtensions.AddSettings"/>).
/// <para>
/// Plan 3 keys keep their names and the ranges their readers already honour (a value a reader would ignore is refused on write):
/// quiet hours may only narrow 08:00-21:00 (R34) and must leave a non-empty window; the reminder lead time is 1..720 hours; the lead
/// SLA 1..10080 minutes; the time zone a Windows id (what <c>usp_CreateTenant</c> accepts). Tiers: <c>CampaignAudienceScope</c> and
/// <c>TimeZone</c> are Operator, the rest Dealer. <c>sms.enabled</c> / <c>email.enabled</c> (Task 4) are Dealer switches at the rooftop
/// whose effective value is clamped by an entitlement (<see cref="EffectiveSettings"/>).
/// </para>
/// </summary>
public static partial class SettingsCatalog
{
    /// <summary>Longest value of any setting, after trimming.</summary>
    public const int MaxValueLength = 500;

    public static readonly TimeOnly QuietHoursEarliest = new(8, 0);
    public static readonly TimeOnly QuietHoursLatest = new(21, 0);

    /// <summary>The audience scope values; the same strings as <c>AudienceScope.OwnStores</c> / <c>AudienceScope.Group</c> in the CRM.</summary>
    public static readonly IReadOnlyList<string> CampaignAudienceScopes = ["OwnStores", "Group"];

    /// <summary>
    /// Upper bound of <c>sms.campaignRatePerMinute</c> (Dealer, rooftop scope, 1..6000, default unset; spec 7.9). Plan 4 Task 14: an SMS campaign
    /// run attempts at most min(the batch size, the brand's campaign throughput per minute, this setting), so the setting can only throttle a
    /// rooftop's campaigns down: a value above the brand's throughput is clamped to it, and unset means the brand's throughput (default 60).
    /// Task 15 adds the entitlement clamp.
    /// </summary>
    public const int MaxCampaignRatePerMinute = 6000;

    // Plan 3 reader ranges (AppointmentService.MaxReminderHours, LeadProcessor.MaxSlaMinutes).
    public const int MaxReminderHours = 720;
    public const int MaxSlaMinutes = 7 * 24 * 60;

    private static readonly IReadOnlyList<SettingDefinition> Ordered =
    [
        new(SettingKeys.QuietHoursStart, SettingType.TimeOfDay, "08:00", SettingScope.Both, EditableBy.Dealer, QuietHoursStartValid),
        new(SettingKeys.QuietHoursEnd, SettingType.TimeOfDay, "21:00", SettingScope.Both, EditableBy.Dealer, QuietHoursEndValid),
        new(SettingKeys.PostalAddress, SettingType.PostalAddress, null, SettingScope.Both, EditableBy.Dealer),
        new(SettingKeys.CampaignAudienceScope, SettingType.Enum, "OwnStores", SettingScope.Tenant, EditableBy.Operator, EnumValues: CampaignAudienceScopes),
        new(SettingKeys.AppointmentReminderHours, SettingType.Int, "24", SettingScope.Both, EditableBy.Dealer, Range(1, MaxReminderHours)),
        new(SettingKeys.AppointmentReminderTemplateId, SettingType.String, null, SettingScope.Both, EditableBy.Dealer, GuidValue),
        new(SettingKeys.LeadResponseSlaMinutes, SettingType.Int, "15", SettingScope.Both, EditableBy.Dealer, Range(1, MaxSlaMinutes)),
        new(SettingKeys.TimeZone, SettingType.String, null, SettingScope.Both, EditableBy.Operator, WindowsTimeZone),
        new(SettingKeys.EmailSenderDisplayName, SettingType.String, null, SettingScope.Rooftop, EditableBy.Dealer, MaxLength(100)),
        new(SettingKeys.SmsSenderName, SettingType.String, null, SettingScope.Both, EditableBy.Dealer, MaxLength(50)),
        // Default null: the brand's throughput. Only lowers the SMS campaign batch (Task 14: CampaignSendJobHandler; Task 15 adds the entitlement clamp).
        new(SettingKeys.SmsCampaignRatePerMinute, SettingType.Int, null, SettingScope.Rooftop, EditableBy.Dealer, Range(1, MaxCampaignRatePerMinute)),
        // Task 4: the dealer's channel switches; clamped by the sms.included / email.included entitlements (EffectiveSettings).
        new(SettingKeys.SmsEnabled, SettingType.Bool, "true", SettingScope.Rooftop, EditableBy.Dealer),
        new(SettingKeys.EmailEnabled, SettingType.Bool, "true", SettingScope.Rooftop, EditableBy.Dealer),
    ];

    /// <summary>Every definition, by key (ordinal).</summary>
    public static IReadOnlyDictionary<string, SettingDefinition> All { get; } = Create(Ordered);

    /// <summary>The definitions in catalog order (the order lists show them in).</summary>
    public static IReadOnlyList<SettingDefinition> Definitions => Ordered;

    /// <summary>A catalog of <paramref name="definitions"/>. Throws on a secret-like key, a duplicate key or an Enum without values.</summary>
    public static IReadOnlyDictionary<string, SettingDefinition> Create(IEnumerable<SettingDefinition> definitions)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        var map = new Dictionary<string, SettingDefinition>(StringComparer.Ordinal);
        foreach (var d in definitions)
        {
            if (string.IsNullOrWhiteSpace(d.Key) || d.Key.Trim() != d.Key)
                throw new InvalidOperationException("A setting key must be non-empty and untrimmed.");
            if (SecretLike().IsMatch(d.Key))
                throw new InvalidOperationException(
                    $"Setting '{d.Key}' looks like a secret. Secrets live only in connection tables (integration.ProviderConnectionSecret), never in settings.");
            if (d.Type == SettingType.Enum && d.EnumValues is not { Count: > 0 })
                throw new InvalidOperationException($"Enum setting '{d.Key}' lists no values.");
            if (!map.TryAdd(d.Key, d))
                throw new InvalidOperationException($"Setting '{d.Key}' is defined twice.");
        }
        return map;
    }

    /// <summary>
    /// The type check: <paramref name="normalized"/> is the value as stored (trimmed; HH:mm; invariant integer; lower-case bool; the
    /// enum value's catalog spelling). Returns an error message, or null when the value has the definition's type.
    /// </summary>
    internal static string? Normalize(SettingDefinition definition, string value, out string normalized)
    {
        normalized = value.Trim();
        if (normalized.Length == 0)
            return "A value is required.";
        if (normalized.Length > MaxValueLength)
            return $"At most {MaxValueLength} characters.";
        var multiLine = definition.Type == SettingType.PostalAddress;
        if (HasControl(normalized, allowNewlines: multiLine))
            return "Control characters are not allowed.";

        switch (definition.Type)
        {
            case SettingType.Int:
                if (!int.TryParse(normalized, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i))
                    return "Must be a whole number.";
                normalized = i.ToString(CultureInfo.InvariantCulture);
                return null;
            case SettingType.Bool:
                if (!bool.TryParse(normalized, out var b))
                    return "Must be true or false.";
                normalized = b ? "true" : "false";
                return null;
            case SettingType.TimeOfDay:
                if (ParseTime(normalized) is not { } t)
                    return "Must be a time of day, HH:mm.";
                normalized = t.ToString("HH:mm", CultureInfo.InvariantCulture);
                return null;
            case SettingType.Enum:
                var candidate = normalized;
                var match = definition.EnumValues!.FirstOrDefault(v => string.Equals(v, candidate, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                    return $"Must be one of {string.Join(", ", definition.EnumValues!)}.";
                normalized = match;
                return null;
            case SettingType.Email:
                return System.Net.Mail.MailAddress.TryCreate(normalized, out var address) && address.Address == normalized && address.DisplayName.Length == 0
                    ? null
                    : "Must be an email address.";
            default:
                return null;
        }
    }

    private static bool HasControl(string value, bool allowNewlines)
    {
        foreach (var c in value)
            if (char.IsControl(c) && !(allowNewlines && c is '\r' or '\n'))
                return true;
        return false;
    }

    internal static TimeOnly? ParseTime(string? value) =>
        value is not null && TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    private static string? QuietHoursStartValid(string value, EffectiveContext context)
    {
        var start = ParseTime(value)!.Value;
        if (start < QuietHoursEarliest || start >= QuietHoursLatest)
            return $"Quiet hours may only narrow the {QuietHoursEarliest:HH\\:mm}-{QuietHoursLatest:HH\\:mm} window: the start must be from {QuietHoursEarliest:HH\\:mm} and before {QuietHoursLatest:HH\\:mm}.";
        var end = ParseTime(context.Effective?.Invoke(SettingKeys.QuietHoursEnd)) ?? QuietHoursLatest;
        return start < end ? null : $"The start must be before the effective {SettingKeys.QuietHoursEnd} ({end:HH\\:mm}); change the end first.";
    }

    private static string? QuietHoursEndValid(string value, EffectiveContext context)
    {
        var end = ParseTime(value)!.Value;
        if (end > QuietHoursLatest || end <= QuietHoursEarliest)
            return $"Quiet hours may only narrow the {QuietHoursEarliest:HH\\:mm}-{QuietHoursLatest:HH\\:mm} window: the end must be after {QuietHoursEarliest:HH\\:mm} and at most {QuietHoursLatest:HH\\:mm}.";
        var start = ParseTime(context.Effective?.Invoke(SettingKeys.QuietHoursStart)) ?? QuietHoursEarliest;
        return start < end ? null : $"The end must be after the effective {SettingKeys.QuietHoursStart} ({start:HH\\:mm}); change the start first.";
    }

    private static Func<string, EffectiveContext, string?> Range(int min, int max) => (value, _) =>
        int.Parse(value, CultureInfo.InvariantCulture) is var n && n >= min && n <= max ? null : $"Must be between {min} and {max}.";

    private static Func<string, EffectiveContext, string?> MaxLength(int max) => (value, _) =>
        value.Length <= max ? null : $"At most {max} characters.";

    private static string? GuidValue(string value, EffectiveContext _) =>
        Guid.TryParseExact(value, "D", out var g) && g != Guid.Empty ? null : "Must be an id (a GUID).";

    /// <summary>A Windows zone id, as <c>usp_CreateTenant</c> checks against <c>sys.time_zone_info</c> (SQL Server knows only those).</summary>
    private static string? WindowsTimeZone(string value, EffectiveContext _) =>
        TimeZoneInfo.TryConvertWindowsIdToIanaId(value, out var _) ? null : "Must be a Windows time zone id, for example \"Eastern Standard Time\".";

    /// <summary>
    /// Whether a name looks like it holds a secret (<c>(?i)(secret|token|password|api[_-]?key|credential|private[_-]?key)</c>). The one
    /// definition: the catalog refuses such setting keys, and provider connections (Plan 4 Task 5) refuse such keys in their non-secret
    /// <c>ConfigJson</c>.
    /// </summary>
    public static bool LooksLikeSecret(string name) => SecretLike().IsMatch(name);

    [GeneratedRegex("(?i)(secret|token|password|api[_-]?key|credential|private[_-]?key)")]
    private static partial Regex SecretLike();
}
