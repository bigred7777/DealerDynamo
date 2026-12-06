namespace DealerPlatform.Crm.Time;

/// <summary>
/// Business-day arithmetic in a rooftop's zone (Task 12, R35: a possible revocation auto-converts two business days after detection).
/// <para>
/// <b>Algorithm.</b> The instant is converted to the rooftop's wall clock. Then whole local days are stepped forward one at a time,
/// counting only Monday to Friday, until <c>days</c> have been counted; the local time of day is kept. The resulting local date-time is
/// converted back to UTC. So Friday 17:00 + 2 is Tuesday 17:00, and Saturday 10:00 + 2 is Tuesday 10:00 (Monday is the first
/// business day counted). A wall-clock time that does not exist on the target day (spring-forward gap) moves to the first valid
/// minute after the gap; one that happens twice (fall-back) takes its first occurrence, the earlier instant. Local days, not 24-hour
/// spans: a DST change in between does not shift the local time.
/// </para>
/// <para><b>Holidays are not considered</b> (no holiday calendar exists): a public holiday counts as a business day.</para>
/// </summary>
public static class BusinessDays
{
    public static DateTime AddBusinessDays(DateTime utc, int days, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentOutOfRangeException.ThrowIfNegative(days);
        var local = RooftopClock.ToLocal(zone, utc);
        var date = DateOnly.FromDateTime(local);
        var counted = 0;
        while (counted < days)
        {
            date = date.AddDays(1);
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                counted++;
        }

        var target = date.ToDateTime(TimeOnly.FromDateTime(local), DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(target))
            target = target.AddMinutes(1);
        if (zone.IsAmbiguousTime(target))
            return DateTime.SpecifyKind(target - zone.GetAmbiguousTimeOffsets(target).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(target, zone);
    }
}
