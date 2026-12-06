namespace DealerPlatform.Crm.Time;

/// <summary>
/// Business-day arithmetic in a rooftop's zone (Task 12, R35: a possible revocation is due two business days after detection).
/// <para>
/// <b>Business day</b>: a local date that is Monday to Friday and not a US federal holiday (fix round 1, U6; <see cref="IsFederalHoliday"/>).
/// </para>
/// <para>
/// <b>Algorithm.</b> The instant is converted to the rooftop's wall clock. If that local date is not a business day (a weekend or a
/// holiday), counting starts from the next business day at the same local time, so a full <c>days</c> business days always pass. Then
/// whole local days are stepped forward one at a time, counting only business days, until <c>days</c> have been counted; the local time of
/// day is kept. The local date-time is converted back to UTC. So Friday 17:00 + 2 is Tuesday 17:00; Saturday 10:00 + 2 is Wednesday 10:00
/// (counting from Monday); Friday 3 July 2026 17:00 (observed Independence Day) + 2 is Wednesday 8 July 17:00. A wall-clock time that does
/// not exist on the target day (spring-forward gap) moves to the first valid minute after the gap; one that happens twice (fall-back)
/// takes its first occurrence. Local days, not 24-hour spans: a DST change in between does not shift the local time.
/// </para>
/// </summary>
public static class BusinessDays
{
    public static DateTime AddBusinessDays(DateTime utc, int days, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentOutOfRangeException.ThrowIfNegative(days);
        var local = RooftopClock.ToLocal(zone, utc);
        var date = DateOnly.FromDateTime(local);
        while (!IsBusinessDay(date))
            date = date.AddDays(1);
        var counted = 0;
        while (counted < days)
        {
            date = date.AddDays(1);
            if (IsBusinessDay(date))
                counted++;
        }

        var target = date.ToDateTime(TimeOnly.FromDateTime(local), DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(target))
            target = target.AddMinutes(1);
        if (zone.IsAmbiguousTime(target))
            return DateTime.SpecifyKind(target - zone.GetAmbiguousTimeOffsets(target).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(target, zone);
    }

    /// <summary>Monday to Friday and not an observed US federal holiday.</summary>
    public static bool IsBusinessDay(DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !IsFederalHoliday(date);

    /// <summary>
    /// Whether <paramref name="date"/> is the observed date of a US federal holiday (5 U.S.C. 6103, as OPM publishes them). The next year's
    /// list is checked too: New Year's Day on a Saturday is observed on 31 December.
    /// </summary>
    public static bool IsFederalHoliday(DateOnly date) =>
        FederalHolidays(date.Year).Contains(date) || FederalHolidays(date.Year + 1).Contains(date);

    /// <summary>
    /// The observed dates of the 11 federal holidays of <paramref name="year"/>, in calendar order: New Year's Day (1 Jan), Birthday of
    /// Martin Luther King Jr. (third Monday of January), Washington's Birthday (third Monday of February), Memorial Day (last Monday of
    /// May), Juneteenth (19 Jun), Independence Day (4 Jul), Labor Day (first Monday of September), Columbus Day (second Monday of October),
    /// Veterans Day (11 Nov), Thanksgiving (fourth Thursday of November) and Christmas (25 Dec). A fixed-date holiday falling on a Saturday
    /// is observed the Friday before, on a Sunday the Monday after. Computed, not a table. (The New Year's Day of <paramref name="year"/> + 1
    /// may be observed in <paramref name="year"/>; it belongs to the next year's list.)
    /// </summary>
    public static DateOnly[] FederalHolidays(int year) =>
    [
        Observed(new DateOnly(year, 1, 1)),
        NthWeekday(year, 1, DayOfWeek.Monday, 3),
        NthWeekday(year, 2, DayOfWeek.Monday, 3),
        LastWeekday(year, 5, DayOfWeek.Monday),
        Observed(new DateOnly(year, 6, 19)),
        Observed(new DateOnly(year, 7, 4)),
        NthWeekday(year, 9, DayOfWeek.Monday, 1),
        NthWeekday(year, 10, DayOfWeek.Monday, 2),
        Observed(new DateOnly(year, 11, 11)),
        NthWeekday(year, 11, DayOfWeek.Thursday, 4),
        Observed(new DateOnly(year, 12, 25)),
    ];

    private static DateOnly Observed(DateOnly date) => date.DayOfWeek switch
    {
        DayOfWeek.Saturday => date.AddDays(-1),
        DayOfWeek.Sunday => date.AddDays(1),
        _ => date,
    };

    private static DateOnly NthWeekday(int year, int month, DayOfWeek day, int n)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)day - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + (7 * (n - 1)));
    }

    private static DateOnly LastWeekday(int year, int month, DayOfWeek day)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var offset = ((int)last.DayOfWeek - (int)day + 7) % 7;
        return last.AddDays(-offset);
    }
}
