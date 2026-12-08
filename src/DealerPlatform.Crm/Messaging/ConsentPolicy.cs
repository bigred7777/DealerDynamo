using System.Data.SqlTypes;
using System.Globalization;
using System.Text.RegularExpressions;
using DealerPlatform.Caching;
using DealerPlatform.Data.Crm;
using Microsoft.Extensions.Logging;
using PhoneNumbers;

namespace DealerPlatform.Crm.Messaging;

/// <summary>The outcome of <see cref="ConsentPolicy.Check"/>: <see cref="Allowed"/>, <see cref="Denied"/> or <see cref="Deferred"/>.</summary>
public abstract record ConsentDecision
{
    private ConsentDecision() { }

    public static readonly ConsentDecision Allow = new Allowed();

    /// <summary>The message may go now.</summary>
    public sealed record Allowed : ConsentDecision;

    /// <summary>The message may not go. <paramref name="Reason"/> is a fixed slug (<see cref="ConsentPolicy"/> constants), never personal data.</summary>
    public sealed record Denied(string Reason) : ConsentDecision;

    /// <summary>Consent is fine but it is quiet hours: the earliest instant (UTC) the message may go.</summary>
    public sealed record Deferred(DateTime NotBeforeUtc) : ConsentDecision;
}

/// <summary>
/// The local-time window in which SMS and automated sends are allowed (ruling R33): <c>[Start, End)</c> on the same local day.
/// Read per rooftop from the <c>TenantSetting</c>s <see cref="StartKey"/> / <see cref="EndKey"/> (<c>HH:mm</c>, rooftop row first, then
/// the tenant row; R13), each defaulting to <see cref="Default"/>'s value, then clamped to it (R34: <c>start = max(setting, 08:00)</c>,
/// <c>end = min(setting, 21:00)</c>), so settings can only narrow the TCPA window. A value that does not parse, or a window empty after
/// clamping, falls back to the whole <see cref="Default"/> window with a warning that names only the setting keys.
/// </summary>
public sealed record QuietHoursWindow(TimeOnly Start, TimeOnly End)
{
    public const string StartKey = DealerPlatform.Settings.SettingKeys.QuietHoursStart;
    public const string EndKey = DealerPlatform.Settings.SettingKeys.QuietHoursEnd;

    /// <summary>08:00-21:00 (TCPA).</summary>
    public static readonly QuietHoursWindow Default = new(new TimeOnly(8, 0), new TimeOnly(21, 0));

    /// <summary>Whether a local wall-clock time is inside the window.</summary>
    public bool Contains(TimeOnly local) => local >= Start && local < End;

    /// <summary>The window for <paramref name="rooftopId"/>; see the type remarks.</summary>
    public static QuietHoursWindow Resolve(TenantSettingsSnapshot settings, Guid rooftopId, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var start = Parse(settings.Setting(StartKey, rooftopId), Default.Start);
        var end = Parse(settings.Setting(EndKey, rooftopId), Default.End);
        // R34: settings may only narrow the TCPA window, never widen it.
        if (start is { } s && end is { } e)
        {
            var clampedStart = s > Default.Start ? s : Default.Start;
            var clampedEnd = e < Default.End ? e : Default.End;
            if (clampedStart < clampedEnd)
                return new QuietHoursWindow(clampedStart, clampedEnd);
        }

        if (logger is not null)
            LogInvalid(logger, StartKey, EndKey);
        return Default;
    }

    private static readonly Action<ILogger, string, string, Exception?> InvalidSettings = LoggerMessage.Define<string, string>(LogLevel.Warning,
        new EventId(1, nameof(InvalidSettings)),
        "The {StartKey}/{EndKey} settings for a rooftop do not parse or leave no time inside the allowed window; using the default window.");

    private static void LogInvalid(ILogger logger, string startKey, string endKey) => InvalidSettings(logger, startKey, endKey, null);

    private static TimeOnly? Parse(string? value, TimeOnly fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        return TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }
}

/// <summary>
/// Quiet hours over several candidate zones (ruling R33). A send is allowed only when "now" is inside the window in EVERY candidate zone.
/// <para>
/// <b>Earliest allowed instant.</b> In one zone the allowed instants form a union of intervals each closed on the left, opening when the
/// local clock reaches <c>Start</c> (or, on a clock change inside the window, at the change). The intersection over zones is therefore a
/// union of left-closed intervals, and each of its intervals begins at the left end of one zone's interval. So the earliest allowed
/// instant at or after now is either now itself or one zone's window-opening instant: <see cref="EarliestAllowed"/> enumerates those
/// openings (per zone, per local day, DST-correct: a start time skipped by a spring-forward gap opens at the first valid minute after
/// the gap, an ambiguous one yields both occurrences; plus every clock change, where the local time can jump into the window) over <see cref="SearchDays"/> days, sorts them and returns the first that is allowed
/// everywhere. Openings are finite and ordered, so the minimum is well defined. When none is found (zones too far apart for the window
/// to overlap: possible only for a window shorter than the zones' spread around the clock, e.g. 09:00-17:00 in New York and
/// Shanghai; the default 13-hour window always overlaps for US zones) there is no instant to defer to and the caller denies.
/// </para>
/// </summary>
public static class QuietHours
{
    /// <summary>How far ahead openings are searched. Daily windows repeat, so an intersection that is empty for a week is empty for good.</summary>
    public const int SearchDays = 8;

    private static readonly PhoneNumberUtil Phones = PhoneNumberUtil.GetInstance();
    private static readonly PhoneNumberToTimeZonesMapper Mapper = PhoneNumberToTimeZonesMapper.GetInstance();

    /// <summary>
    /// The zones quiet hours are checked in: those libphonenumber maps <paramref name="e164Phone"/> to (IANA ids; unknown ids are
    /// ignored; the mapper's "unknown" marker contributes none), then the rooftop's. Distinct by id. Email (null phone): the rooftop's.
    /// </summary>
    public static IReadOnlyList<TimeZoneInfo> CandidateZones(string? e164Phone, TimeZoneInfo rooftopZone)
    {
        ArgumentNullException.ThrowIfNull(rooftopZone);
        var zones = new List<TimeZoneInfo>();
        if (!string.IsNullOrWhiteSpace(e164Phone))
        {
            IList<string> ids;
            try
            {
                ids = Mapper.GetTimeZonesForNumber(Phones.Parse(e164Phone, "US"));
            }
            catch (NumberParseException)
            {
                ids = [];
            }

            var unknown = Mapper.GetUnknownTimeZone();
            foreach (var id in ids)
            {
                if (string.Equals(id, unknown, StringComparison.Ordinal) || !TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone))
                    continue;
                if (!zones.Any(z => z.Id == zone.Id))
                    zones.Add(zone);
            }
        }

        if (!zones.Any(z => z.Id == rooftopZone.Id))
            zones.Add(rooftopZone);
        return zones;
    }

    /// <summary>Whether <paramref name="utc"/> is inside <paramref name="window"/> in every one of <paramref name="zones"/>.</summary>
    public static bool IsAllowed(DateTime utc, QuietHoursWindow window, IReadOnlyList<TimeZoneInfo> zones)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zones);
        var at = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        foreach (var zone in zones)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(at, zone);
            if (!window.Contains(TimeOnly.FromDateTime(local)))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Plan 4 Task 9 (spec 7.1, ValidityPeriod): how long from <paramref name="nowUtc"/> until the window closes in the first of
    /// <paramref name="zones"/> to close (the strictest zone), or null when <paramref name="nowUtc"/> is not inside the window in every
    /// zone. Per zone, the close is today's local <see cref="QuietHoursWindow.End"/>: a local end skipped by a spring-forward gap closes at
    /// the first valid minute after it, an ambiguous one at its first occurrence (the earlier, the conservative choice).
    /// </summary>
    public static TimeSpan? TimeUntilClose(DateTime nowUtc, QuietHoursWindow window, IReadOnlyList<TimeZoneInfo> zones)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zones);
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        if (zones.Count == 0 || !IsAllowed(now, window, zones))
            return null;
        TimeSpan? least = null;
        foreach (var zone in zones)
        {
            var local = TimeZoneInfo.ConvertTimeFromUtc(now, zone);
            var close = DateOnly.FromDateTime(local).ToDateTime(window.End, DateTimeKind.Unspecified);
            while (zone.IsInvalidTime(close))
                close = close.AddMinutes(1);
            var closeUtc = zone.IsAmbiguousTime(close)
                ? zone.GetAmbiguousTimeOffsets(close).Select(o => DateTime.SpecifyKind(close - o, DateTimeKind.Utc)).Min()
                : TimeZoneInfo.ConvertTimeToUtc(close, zone);
            var left = closeUtc - now;
            if (least is null || left < least)
                least = left;
        }

        return least is { } l && l > TimeSpan.Zero ? l : TimeSpan.Zero;
    }

    /// <summary>
    /// The earliest instant at or after <paramref name="nowUtc"/> allowed in every zone (UTC), or null when there is none within
    /// <see cref="SearchDays"/> days. See the type remarks for why this is well defined.
    /// </summary>
    public static DateTime? EarliestAllowed(DateTime nowUtc, QuietHoursWindow window, IReadOnlyList<TimeZoneInfo> zones)
    {
        ArgumentNullException.ThrowIfNull(zones);
        if (zones.Count == 0)
            throw new ArgumentException("At least one zone is required.", nameof(zones));
        var now = DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc);
        if (IsAllowed(now, window, zones))
            return now;

        var openings = new List<DateTime>();
        foreach (var zone in zones)
        {
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, zone));
            for (var d = -1; d <= SearchDays; d++)
                openings.AddRange(Openings(zone, today.AddDays(d), window.Start));
            // A clock change can move the local time INTO the window without passing Start (falling back from after End to before it).
            openings.AddRange(Transitions(zone, now, now.AddDays(SearchDays + 1)));
        }

        foreach (var t in openings.Where(t => t > now).Distinct().Order())
        {
            if (IsAllowed(t, window, zones))
                return t;
        }

        return null;
    }

    /// <summary>The instants (to the minute) in [from, to) where <paramref name="zone"/>'s UTC offset changes; found hourly, then bisected.</summary>
    private static IEnumerable<DateTime> Transitions(TimeZoneInfo zone, DateTime from, DateTime to)
    {
        if (!zone.SupportsDaylightSavingTime && zone.GetAdjustmentRules().Length == 0)
            yield break;
        var start = new DateTime(from.Ticks - from.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        for (var t = start; t < to; t = t.AddHours(1))
        {
            var next = t.AddHours(1);
            if (zone.GetUtcOffset(t) == zone.GetUtcOffset(next))
                continue;
            // Invariant: offset(lo) differs from offset(hi); narrow to adjacent minutes. hi is the first minute of the new offset.
            var (lo, hi) = (t, next);
            while (hi - lo > TimeSpan.FromMinutes(1))
            {
                var mid = lo.AddMinutes((int)((hi - lo).TotalMinutes / 2));
                if (zone.GetUtcOffset(mid) == zone.GetUtcOffset(lo))
                    lo = mid;
                else
                    hi = mid;
            }

            yield return hi;
        }
    }

    /// <summary>
    /// The UTC instants at which <paramref name="zone"/>'s local clock reaches <paramref name="start"/> on <paramref name="date"/>: one
    /// normally, the first valid minute after a gap that skips it, both occurrences when it is ambiguous.
    /// </summary>
    private static IEnumerable<DateTime> Openings(TimeZoneInfo zone, DateOnly date, TimeOnly start)
    {
        var local = date.ToDateTime(start, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            var probe = local;
            while (zone.IsInvalidTime(probe))
                probe = probe.AddMinutes(1);
            local = probe;
        }

        if (zone.IsAmbiguousTime(local))
        {
            foreach (var offset in zone.GetAmbiguousTimeOffsets(local))
                yield return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
            yield break;
        }

        yield return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}

/// <summary>
/// Consent and quiet hours for one outbound message (spec 3, TCPA / CAN-SPAM; rulings R32 and R33). Pure: the caller loads the consent
/// history and resolves the zones and window.
/// <list type="bullet">
/// <item><b>Latest row wins.</b> Of the rows for exactly (<paramref name="channel"/>, <paramref name="normalizedPoint"/>) the newest by
/// <c>CapturedAt</c> decides; ties go to the later <c>CreatedAt</c>, then to an opt-out, then to the larger id in SQL Server order, exactly
/// as <c>ConsentQueries.LatestPerContactPoint</c> (so the customer 360 and this policy agree). An opt-out wins for every purpose.</item>
/// <item><b>SMS.</b> The latest row must be <c>OptIn</c>, else <see cref="SmsNoOptIn"/>. For <c>Automated</c> and <c>Marketing</c> that
/// opt-in must also be <c>ConsentBasis.Written</c> with a non-empty <c>EvidenceRef</c>, else <see cref="SmsRequiresWrittenConsent"/>.
/// <c>Transactional</c> and <c>Conversational</c> accept any basis.</item>
/// <item><b>Who captured it</b> (Plan 4 Task 8, U-P4-7, spec 7.7/7.9). For <c>Automated</c> and <c>Marketing</c> SMS, a written opt-in that is
/// <c>ConsentCapturedBy.ThirdPartyLead</c> qualifies only when <paramref name="thirdParty"/> says every override condition holds
/// (<see cref="ThirdPartyConsentFacts.Qualifies"/>); otherwise (or with no facts) <see cref="SmsConsentThirdParty"/>. Checked before the
/// written-consent rule, so unqualified third-party consent is always reported as such. <c>Transactional</c> and <c>Conversational</c> SMS and all email are unaffected.</item>
/// <item><b>Email.</b> Refused (<see cref="EmailOptedOut"/>) only when the latest row is <c>OptOut</c>; the basis does not matter.</item>
/// <item><b>Possible revocation</b> (Task 12, R35). <paramref name="possibleRevocationPending"/>: an Open <c>crm.PossibleRevocation</c>
/// exists for exactly this channel and point. Then <c>Automated</c> and <c>Marketing</c> sends are refused with
/// <see cref="PossibleRevocationPending"/> (after the consent checks above); <c>Transactional</c> and <c>Conversational</c> are unaffected.</item>
/// <item><b>Quiet hours</b> (after consent: a denial is reported before a deferral) apply to SMS for every purpose and to email for
/// <c>Automated</c> and <c>Marketing</c>: outside the window in any candidate zone → <see cref="ConsentDecision.Deferred"/> at
/// <see cref="QuietHours.EarliestAllowed"/>, or <see cref="NoCommonWindow"/> when the zones never share a moment of the window.</item>
/// </list>
/// <para>
/// <b>Signature change from the brief (R33).</b> The brief's single <c>TimeZoneInfo zone</c> became <paramref name="window"/> plus
/// <paramref name="zones"/> (from <see cref="QuietHours.CandidateZones"/>), so quiet hours are checked in the recipient's zones as well as
/// the rooftop's, with a per-rooftop window. The history rows carry <c>Basis</c> and <c>EvidenceRef</c> (R32).
/// </para>
/// </summary>
public static class ConsentPolicy
{
    public const string SmsNoOptIn = "sms-no-optin";
    public const string SmsRequiresWrittenConsent = "sms-requires-written-consent";
    public const string EmailOptedOut = "email-opted-out";
    public const string NoCommonWindow = "quiet-hours-no-common-window";
    public const string UnsupportedChannel = "unsupported-channel";
    public const string PossibleRevocationPending = "possible-revocation-pending";

    /// <summary>Plan 4 Task 8: an automated or marketing SMS whose opt-in came with a third-party lead and does not meet the override.</summary>
    public const string SmsConsentThirdParty = "sms-consent-third-party";

    public static ConsentDecision Check(
        ContactChannel channel, string normalizedPoint, MessagePurpose purpose, DateTime nowUtc, QuietHoursWindow window,
        IReadOnlyList<TimeZoneInfo> zones, IReadOnlyList<ContactConsent> history, bool possibleRevocationPending = false,
        ThirdPartyConsentFacts? thirdParty = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPoint);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zones);
        ArgumentNullException.ThrowIfNull(history);

        var latest = Latest(history, channel, normalizedPoint);
        var automated = IsAutomated(purpose);

        bool quietHoursApply;
        switch (channel)
        {
            case ContactChannel.Sms:
                if (latest is not { Status: ConsentStatus.OptIn })
                    return new ConsentDecision.Denied(SmsNoOptIn);
                // Spec 7.7 (fix round 1, I3): third-party consent is refused for what it is, before the written-basis rule.
                if (automated && latest.CapturedBy != ConsentCapturedBy.Dealer && thirdParty is not { Qualifies: true })
                    return new ConsentDecision.Denied(SmsConsentThirdParty);
                if (automated && !IsProvenWritten(latest.Basis, latest.EvidenceRef))
                    return new ConsentDecision.Denied(SmsRequiresWrittenConsent);
                quietHoursApply = true;
                break;
            case ContactChannel.Email:
                if (latest is { Status: ConsentStatus.OptOut })
                    return new ConsentDecision.Denied(EmailOptedOut);
                quietHoursApply = automated;
                break;
            default:
                return new ConsentDecision.Denied(UnsupportedChannel);
        }

        if (automated && possibleRevocationPending)
            return new ConsentDecision.Denied(PossibleRevocationPending);
        if (!quietHoursApply)
            return ConsentDecision.Allow;
        var earliest = QuietHours.EarliestAllowed(nowUtc, window, zones);
        if (earliest is not { } at)
            return new ConsentDecision.Denied(NoCommonWindow);
        return at <= DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc) ? ConsentDecision.Allow : new ConsentDecision.Deferred(at);
    }

    /// <summary>Whether <paramref name="purpose"/> is one the strict consent rules apply to (<c>Automated</c>, <c>Marketing</c>).</summary>
    /// <summary>
    /// Whether an opt-in is proven written consent: <c>Written</c> with a non-empty <c>EvidenceRef</c>, what an Automated or Marketing SMS
    /// needs (R31/R32). Shared with lead intake (user decision 4: only such a dealer opt-in keeps a strong third-party consent out) and the
    /// third-party consent kill switch, so the three never drift apart.
    /// </summary>
    public static bool IsProvenWritten(ConsentBasis basis, string? evidenceRef) =>
        basis == ConsentBasis.Written && !string.IsNullOrWhiteSpace(evidenceRef);

    public static bool IsAutomated(MessagePurpose purpose) => purpose is MessagePurpose.Automated or MessagePurpose.Marketing;

    /// <summary>
    /// The deciding row of <paramref name="history"/> for exactly (<paramref name="channel"/>, <paramref name="normalizedPoint"/>): newest
    /// <c>CapturedAt</c>, then the later <c>CreatedAt</c>, then an opt-out, then the larger id in SQL Server order (as
    /// <c>ConsentQueries.LatestPerContactPoint</c>); null when there is none.
    /// </summary>
    public static ContactConsent? Latest(IReadOnlyList<ContactConsent> history, ContactChannel channel, string normalizedPoint)
    {
        ArgumentNullException.ThrowIfNull(history);
        return history
            .Where(c => c.Channel == channel && string.Equals(c.ContactPoint, normalizedPoint, StringComparison.Ordinal))
            .OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.CreatedAt)
            // Full tie: the opt-out wins (I1), then the larger id in SQL Server's uniqueidentifier order, as ConsentQueries does.
            .ThenBy(c => c.Status == ConsentStatus.OptOut ? 0 : 1)
            .ThenByDescending(c => new SqlGuid(c.Id))
            .FirstOrDefault();
    }
}

/// <summary>
/// What the third-party override (Plan 4 Task 8, spec 7.9) needs to know about one <c>ThirdPartyLead</c> opt-in, loaded by the caller
/// (<see cref="ThirdPartyConsent.FactsAsync"/>) so <see cref="ConsentPolicy.Check"/> stays pure.
/// </summary>
/// <param name="EntitlementEffective"><c>sms.allowThirdPartyLeadConsent</c> is effective for the rooftop now.</param>
/// <param name="SourceAllowlisted">The consent's lead source (from its evidence) is on the tenant's allowlist.</param>
/// <param name="DisclosureText">The stored disclosure text, or null when the consent has no evidence row.</param>
/// <param name="HasIpOrCertificate">The evidence carries an IP address or a certificate reference (the CHECK guarantees it for a stored row).</param>
/// <param name="LegalNames">The rooftop's and the group's legal names, as configured (business profiles); empty when none is.</param>
public sealed record ThirdPartyConsentFacts(
    bool EntitlementEffective, bool SourceAllowlisted, string? DisclosureText, bool HasIpOrCertificate, IReadOnlyList<string> LegalNames)
{
    /// <summary>A legal name with fewer non-whitespace characters than this never matches: it would name nobody in particular.</summary>
    public const int MinLegalNameLength = 3;

    /// <summary>
    /// All four conditions: the entitlement, the allowlist, proof (disclosure plus IP or certificate), and the disclosure naming the
    /// rooftop's or the group's legal name (<see cref="NamesDealer"/>; with no usable legal name configured the rule fails, ruling R12).
    /// </summary>
    public bool Qualifies
    {
        get
        {
            if (!EntitlementEffective || !SourceAllowlisted || !HasIpOrCertificate || DisclosureText is not { } text || string.IsNullOrWhiteSpace(text))
                return false;
            return LegalNames.Any(n => NamesDealer(text, n));
        }
    }

    /// <summary>
    /// Whether <paramref name="disclosure"/> names <paramref name="legalName"/> as whole words (fix round 1, M5): case-insensitive, any run of
    /// whitespace in the name matching any run in the text, and no letter or digit directly before or after (so "Ford" is not found in
    /// "Stanford"). A name shorter than <see cref="MinLegalNameLength"/> never matches.
    /// </summary>
    public static bool NamesDealer(string? disclosure, string? legalName)
    {
        var words = (legalName ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // Fix round 2 (N3): letters, digits and signs count, whitespace does not ("A B" is two characters).
        if (string.IsNullOrWhiteSpace(disclosure) || words.Sum(w => w.Length) < MinLegalNameLength)
            return false;
        var pattern = @"(?<![\p{L}\p{N}])" + string.Join(@"\s+", words.Select(Regex.Escape)) + @"(?![\p{L}\p{N}])";
        return Regex.IsMatch(disclosure, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    }
}
