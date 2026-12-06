using System.Collections.Concurrent;
using DealerPlatform.Caching;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Crm.Time;

/// <summary>
/// A rooftop's local time. Times are stored in UTC; local days, quiet hours and dashboards convert here, DST-correctly.
/// <para>
/// Zone source: the <c>TenantSetting</c> <see cref="SettingKey"/> (a Windows id, validated against <c>sys.time_zone_info</c> when the
/// tenant is created), read through <see cref="ITenantSettingsCache"/> for the scope's tenant (<see cref="ITenantContext"/>), and
/// resolved with <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> (ICU maps Windows ids on Linux). The global constraint's "a
/// rooftop row overrides the tenant row" cannot apply yet: <c>platform.TenantSetting</c> has no RooftopId column, so every rooftop
/// of a tenant shares the tenant's zone and <c>rooftopId</c> is not consulted. When a rooftop override arrives, only
/// <see cref="ZoneForAsync"/> changes.
/// </para>
/// <para>
/// A missing or unknown zone throws rather than falling back to UTC: a silent fallback would move quiet hours by several hours.
/// </para>
/// Scoped (one tenant per request or message scope).
/// </summary>
public sealed class RooftopClock(ITenantSettingsCache settings, ITenantContext tenant)
{
    public const string SettingKey = "TimeZone";

    // TimeZoneInfo lookups by id are not free; the ids in use are few. Process-wide, keyed by the id string only.
    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Zones = new(StringComparer.Ordinal);

    /// <summary>The rooftop's zone (the tenant's, see the class remarks).</summary>
    public async Task<TimeZoneInfo> ZoneForAsync(Guid rooftopId, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("RooftopClock needs a tenant context.");
        var snapshot = await settings.GetAsync(tenantId, ct);
        if (!snapshot.Settings.TryGetValue(SettingKey, out var id) || string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException($"Tenant {tenantId} has no {SettingKey} setting.");
        return Zones.GetOrAdd(id, static key =>
        {
            try
            {
                return TimeZoneInfo.FindSystemTimeZoneById(key);
            }
            catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new InvalidOperationException($"Unknown time zone id '{key}' in the {SettingKey} setting.", e);
            }
        });
    }

    /// <summary>
    /// Synchronous form of <see cref="ZoneForAsync"/>. The settings cache answers from memory almost always (local copy, 30 s); on
    /// a miss this blocks the thread on Redis/SQL. Prefer the async form on hot paths.
    /// </summary>
    public TimeZoneInfo ZoneFor(Guid rooftopId) => ZoneForAsync(rooftopId, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary><paramref name="utc"/> as the rooftop's wall-clock time (Kind Unspecified).</summary>
    public DateTime ToLocal(Guid rooftopId, DateTime utc) => ToLocal(ZoneFor(rooftopId), utc);

    public async Task<DateTime> ToLocalAsync(Guid rooftopId, DateTime utc, CancellationToken ct) => ToLocal(await ZoneForAsync(rooftopId, ct), utc);

    /// <summary>
    /// The UTC instants bounding the rooftop-local dates <paramref name="from"/>..<paramref name="to"/> (both inclusive):
    /// <c>[start of from, start of the day after to)</c>. A local day is 23 or 25 hours long when the clocks change.
    /// </summary>
    public (DateTime fromUtc, DateTime toUtcExclusive) DayRange(Guid rooftopId, DateOnly from, DateOnly to) => DayRange(ZoneFor(rooftopId), from, to);

    public async Task<(DateTime fromUtc, DateTime toUtcExclusive)> DayRangeAsync(Guid rooftopId, DateOnly from, DateOnly to, CancellationToken ct) =>
        DayRange(await ZoneForAsync(rooftopId, ct), from, to);

    /// <summary><paramref name="utc"/> (Kind Utc or Unspecified, read as UTC; Local is refused) in <paramref name="zone"/>.</summary>
    public static DateTime ToLocal(TimeZoneInfo zone, DateTime utc)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (utc.Kind == DateTimeKind.Local)
            throw new ArgumentException("Expected a UTC time, got DateTimeKind.Local.", nameof(utc));
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
    }

    /// <inheritdoc cref="DayRange(Guid, DateOnly, DateOnly)"/>
    public static (DateTime fromUtc, DateTime toUtcExclusive) DayRange(TimeZoneInfo zone, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (to < from)
            throw new ArgumentException($"'to' ({to:O}) is before 'from' ({from:O}).", nameof(to));
        return (StartOfDayUtc(zone, from), StartOfDayUtc(zone, to.AddDays(1)));
    }

    /// <summary>
    /// The first instant of a local date. Where local midnight does not exist (clocks jump forward at 00:00, as in Chile or
    /// historically Brazil), the day starts at the first local time after the gap; where it happens twice, at the first occurrence.
    /// </summary>
    private static DateTime StartOfDayUtc(TimeZoneInfo zone, DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // Gaps are whole minutes and at most a few hours; walk to the first valid minute.
            var probe = local;
            while (zone.IsInvalidTime(probe))
                probe = probe.AddMinutes(1);
            local = probe;
        }

        if (zone.IsAmbiguousTime(local))
        {
            // The first occurrence has the larger offset (daylight time), i.e. the earlier UTC instant.
            var offset = zone.GetAmbiguousTimeOffsets(local).Max();
            return DateTime.SpecifyKind(local - offset, DateTimeKind.Utc);
        }

        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }
}
