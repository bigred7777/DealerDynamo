using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The values a template may merge (Plan 3 Task 11). Personal data: never log an instance. A null value renders as an empty string.
/// <paramref name="AppointmentStartLocal"/> is already in the rooftop's local time (the caller converts with the rooftop's zone).
/// </summary>
public sealed record MergeData(
    string? CustomerFirstName = null,
    string? CustomerLastName = null,
    string? SalespersonName = null,
    string? SalespersonEmail = null,
    string? RooftopName = null,
    string? RooftopPhone = null,
    int? VehicleYear = null,
    string? VehicleMake = null,
    string? VehicleModel = null,
    DateTime? AppointmentStartLocal = null)
{
    // Records print every member; this one holds personal data, so print nothing if it ever reaches a log by accident.
    private bool PrintMembers(System.Text.StringBuilder builder) => false;
}

/// <summary>
/// Merge-field templates (Plan 3 Task 11): <c>{{field}}</c> with a fixed whitelist (<see cref="Fields"/>), matched case-insensitively,
/// optional spaces inside the braces. No logic, no loops, no expressions, no code: anything else between <c>{{</c> and <c>}}</c> is an
/// unknown field, which <see cref="Validate"/> reports (templates are refused at save time) and <see cref="Render"/> leaves as it is.
/// <para>
/// Rendering is a single pass, so a value that itself looks like <c>{{field}}</c> is never expanded. For email the VALUES are
/// HTML-encoded (the template's own markup is the author's and is kept); SMS is plain text. A missing value renders as empty.
/// <c>appointment.start</c> is formatted <see cref="AppointmentFormat"/> with the invariant culture (e.g. <c>Sun Nov 1 9:30 PM</c>).
/// </para>
/// </summary>
public static partial class TemplateRenderer
{
    /// <summary>The longest SMS body (template text, and rendered text at send time): 10 concatenated segments.</summary>
    public const int MaxSmsLength = 1600;

    /// <summary>The longest email body accepted (template text and rendered text).</summary>
    public const int MaxEmailLength = 100_000;

    /// <summary>The longest subject (crm.MessageTemplate.Subject and crm.Message.Subject are nvarchar(200)).</summary>
    public const int MaxSubjectLength = 200;

    public const string AppointmentFormat = "ddd MMM d h:mm tt";

    private static readonly Dictionary<string, Func<MergeData, string?>> Resolvers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["customer.firstName"] = d => d.CustomerFirstName,
        ["customer.lastName"] = d => d.CustomerLastName,
        ["salesperson.name"] = d => d.SalespersonName,
        ["salesperson.email"] = d => d.SalespersonEmail,
        ["rooftop.name"] = d => d.RooftopName,
        ["rooftop.phone"] = d => d.RooftopPhone,
        ["vehicle.year"] = d => d.VehicleYear?.ToString(CultureInfo.InvariantCulture),
        ["vehicle.make"] = d => d.VehicleMake,
        ["vehicle.model"] = d => d.VehicleModel,
        ["appointment.start"] = d => d.AppointmentStartLocal?.ToString(AppointmentFormat, CultureInfo.InvariantCulture),
    };

    /// <summary>The whitelisted merge fields.</summary>
    public static IReadOnlyCollection<string> Fields => Resolvers.Keys;

    // Lazy, single line: "{{" then the shortest run up to "}}". Bounded by the input; no backtracking blow-up.
    [GeneratedRegex(@"\{\{(.*?)\}\}", RegexOptions.Singleline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Token();

    /// <summary>Every unknown field in <paramref name="text"/> (trimmed, at most 64 characters each, distinct, in order); empty when all are whitelisted.</summary>
    public static IReadOnlyList<string> Validate(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var unknown = new List<string>();
        foreach (Match m in Token().Matches(text))
        {
            var name = m.Groups[1].Value.Trim();
            if (!Resolvers.ContainsKey(name))
            {
                var shown = name.Length > 64 ? name[..64] : name;
                if (!unknown.Contains(shown, StringComparer.Ordinal))
                    unknown.Add(shown);
            }
        }

        return unknown;
    }

    /// <summary>Replaces each whitelisted field with its value (HTML-encoded when <paramref name="htmlEncode"/>); unknown fields stay as written.</summary>
    public static string Render(string text, MergeData data, bool htmlEncode)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(data);
        return Token().Replace(text, m =>
        {
            if (!Resolvers.TryGetValue(m.Groups[1].Value.Trim(), out var resolve))
                return m.Value;
            var value = resolve(data) ?? "";
            return htmlEncode ? WebUtility.HtmlEncode(value) : value;
        });
    }
}
