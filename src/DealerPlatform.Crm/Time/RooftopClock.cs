using System.Collections.Concurrent;
using DealerPlatform.Caching;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Crm.Time;

/// <summary>
/// A rooftop's local time. Times are stored in UTC; local days, quiet hours and dashboards convert here, DST-correctly.
/// <para>
/// Zone source: the <c>TenantSetting</c> <see cref="SettingKey"/> (a Windows id, validated against <c>sys.time_zone_info</c> when the
/// tenant is created), read through <see cref="ITenantSettingsCache"/> for the scope's tenant (<see cref="ITenantContext"/>): the
/// rooftop's own row first, then the tenant row (ruling R13), resolved with <see cref="TimeZoneInfo.FindSystemTimeZoneById"/> (ICU
/// maps Windows ids on Linux).
/// </para>
/// <para>
/// A missing or unknown zone throws rather than falling back to UTC: a silent fallback would move quiet hours by several hours.
/// </para>
/// Scoped (one tenant per request or message scope).
/// </summary>
public sealed class RooftopClock(ITenantSettingsCache settings, ITenantContext tenant)
{
    public const string SettingKey = DealerPlatform.Settings.SettingKeys.TimeZone;

    // TimeZoneInfo lookups by id are not free; the ids in use are few. Process-wide, keyed by the id string only.
    private static readonly ConcurrentDictionary<string, TimeZoneInfo> Zones = new(StringComparer.Ordinal);

    /// <summary>The rooftop's zone: its own <see cref="SettingKey"/> row, else the tenant's.</summary>
    public async Task<TimeZoneInfo> ZoneForAsync(Guid rooftopId, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("RooftopClock needs a tenant context.");
        return Zone(await settings.GetAsync(tenantId, ct), tenantId, rooftopId);
    }

    /// <summary>
    /// As <see cref="ZoneForAsync"/>, but null instead of throwing when neither the rooftop nor the tenant has a <see cref="SettingKey"/>
    /// value, or the value is not a known zone (CRM daily work Task 6: My day still answers what does not depend on the store's day). For
    /// every value the settings accept (Windows ids), <c>/api/me</c> answers an empty time zone in exactly these cases. It converts with
    /// <c>TimeZoneInfo.TryConvertWindowsIdToIanaId</c>, not this lookup, so a value written past the settings
    /// check (an IANA id put in by hand) can resolve here while <c>/api/me</c> answers it empty.
    /// </summary>
    public async Task<TimeZoneInfo?> TryZoneForAsync(Guid rooftopId, CancellationToken ct)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("RooftopClock needs a tenant context.");
        return Lookup(await settings.GetAsync(tenantId, ct), rooftopId, out _, out _);
    }

    /// <summary>
    /// The rooftop's zone from an already loaded settings snapshot (same rules as <see cref="ZoneForAsync"/>): for stateless services
    /// that run on a passed-in context rather than in a scope with an <see cref="ITenantContext"/> (Task 11 message sending).
    /// </summary>
    public static TimeZoneInfo Zone(TenantSettingsSnapshot snapshot, Guid tenantId, Guid rooftopId) => Zone(snapshot, tenantId, (Guid?)rooftopId);

    /// <summary>
    /// As <see cref="Zone(TenantSettingsSnapshot, Guid, Guid)"/>; a null <paramref name="rooftopId"/> reads the tenant row only (Plan 4
    /// Task 7: a send with no rooftop is metered at tenant level).
    /// </summary>
    public static TimeZoneInfo Zone(TenantSettingsSnapshot snapshot, Guid tenantId, Guid? rooftopId)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (Lookup(snapshot, rooftopId, out var id, out var failure) is { } zone)
            return zone;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException(rooftopId is null
                ? $"Tenant {tenantId} has no {SettingKey} setting."
                : $"Rooftop {rooftopId} of tenant {tenantId} has no {SettingKey} setting (rooftop or tenant).");
        throw new InvalidOperationException($"Unknown time zone id '{id}' in the {SettingKey} setting.", failure);
    }

    /// <summary>
    /// The one zone lookup behind <see cref="Zone(TenantSettingsSnapshot, Guid, Guid?)"/> (which throws on null) and
    /// <see cref="TryZoneForAsync"/> (which answers null), so the two cannot drift: the <see cref="SettingKey"/> value (the rooftop's row
    /// first, then the tenant's; a null <paramref name="rooftopId"/> reads the tenant row only) resolved with
    /// <see cref="TimeZoneInfo.FindSystemTimeZoneById"/>. Null when the value is missing or blank (<paramref name="id"/> blank) or not a
    /// known zone (<paramref name="failure"/> says why). Known zones are cached by id; an unknown id is not.
    /// </summary>
    private static TimeZoneInfo? Lookup(TenantSettingsSnapshot snapshot, Guid? rooftopId, out string? id, out Exception? failure)
    {
        failure = null;
        id = snapshot.Setting(SettingKey, rooftopId);
        if (string.IsNullOrWhiteSpace(id))
            return null;
        if (Zones.TryGetValue(id, out var known))
            return known;
        try
        {
            return Zones.GetOrAdd(id, TimeZoneInfo.FindSystemTimeZoneById(id));
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            failure = e;
            return null;
        }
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
