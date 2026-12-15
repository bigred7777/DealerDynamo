using System.Globalization;
using System.Net;
using System.Text;

namespace DealerPlatform.Crm.Messaging;

/// <summary>
/// The values a template may merge (Plan 3 Task 11). Personal data: never log an instance. A null value renders as an empty string.
/// <paramref name="AppointmentStartLocal"/> is already in the rooftop's local time (the caller converts with the rooftop's zone).
/// <paramref name="AppointmentStartText"/>, when set, is <c>appointment.start</c> already formatted (Task 15 reminders) and wins.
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
    DateTime? AppointmentStartLocal = null,
    string? AppointmentStartText = null)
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
public static class TemplateRenderer
{
    /// <summary>The longest SMS body (template text, and rendered text at send time): 10 concatenated segments.</summary>
    public const int MaxSmsLength = 1600;

    /// <summary>The longest email body accepted (template text and rendered text).</summary>
    public const int MaxEmailLength = 100_000;

    /// <summary>The longest subject (crm.MessageTemplate.Subject and crm.Message.Subject are nvarchar(200)).</summary>
    public const int MaxSubjectLength = 200;

    public const string AppointmentFormat = "ddd MMM d h:mm tt";

    /// <summary>The readable form appointment reminders use for <c>appointment.start</c> (Task 15), e.g. <c>Tue, Dec 8 at 2:30 PM</c>.</summary>
    public const string ReminderFormat = "ddd, MMM d 'at' h:mm tt";

    /// <summary><paramref name="local"/> (rooftop wall-clock time) in <see cref="ReminderFormat"/>, invariant culture.</summary>
    public static string FormatReminderStart(DateTime local) => local.ToString(ReminderFormat, CultureInfo.InvariantCulture);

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
        ["appointment.start"] = d => d.AppointmentStartText ?? d.AppointmentStartLocal?.ToString(AppointmentFormat, CultureInfo.InvariantCulture),
    };

    private static readonly HashSet<string> SalespersonFields = new(["salesperson.name", "salesperson.email"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="text"/> uses a field of the sending user (<c>salesperson.name</c>, <c>salesperson.email</c>), in any case.</summary>
    public static bool UsesSalesperson(string? text) =>
        !string.IsNullOrEmpty(text) && Tokens(text).Any(t => SalespersonFields.Contains(t.Name));

    /// <summary>The whitelisted merge fields.</summary>
    public static IReadOnlyCollection<string> Fields => Resolvers.Keys;

    /// <summary>
    /// The <c>{{...}}</c> tokens of <paramref name="text"/> left to right: each from the next <c>{{</c> to the first <c>}}</c> after it
    /// (what a lazy <c>\{\{(.*?)\}\}</c> matches). Linear: when no <c>}}</c> remains the scan stops, so no input can make it quadratic
    /// or time out (R34).
    /// </summary>
    private static IEnumerable<(int Start, int End, string Name)> Tokens(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var open = text.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
                yield break;
            var close = text.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0)
                yield break;
            yield return (open, close + 2, text[(open + 2)..close].Trim());
            i = close + 2;
        }
    }

    /// <summary>Every unknown field in <paramref name="text"/> (trimmed, at most 64 characters each, distinct, in order); empty when all are whitelisted.</summary>
    public static IReadOnlyList<string> Validate(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];
        var unknown = new List<string>();
        foreach (var (_, _, name) in Tokens(text))
        {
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
        var result = new StringBuilder(text.Length);
        var last = 0;
        foreach (var (start, end, name) in Tokens(text))
        {
            if (!Resolvers.TryGetValue(name, out var resolve))
                continue;
            var value = resolve(data) ?? "";
            result.Append(text, last, start - last).Append(htmlEncode ? WebUtility.HtmlEncode(value) : value);
            last = end;
        }

        return result.Append(text, last, text.Length - last).ToString();
    }
}
