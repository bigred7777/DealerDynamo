using DealerPlatform.Caching;
using DealerPlatform.Crm.Time;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tenancy;

namespace DealerPlatform.Crm.Tests.Time;

public sealed class RooftopClockTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid Rooftop = Guid.NewGuid();

    private static RooftopClock Clock(string? zone, FakeSettings? settings = null) =>
        new(settings ?? new FakeSettings(zone), new FixedTenant(Tenant));

    [Fact]
    public void RooftopClock_day_range_handles_dst()
    {
        // America/New_York ("Eastern Standard Time"): clocks go forward at 02:00 on 2026-03-08, so that day has 23 hours.
        var clock = Clock("Eastern Standard Time");
        var (from, to) = clock.DayRange(Rooftop, new DateOnly(2026, 3, 8), new DateOnly(2026, 3, 8));
        Assert.Equal(new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc), from);
        Assert.Equal(new DateTime(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc), to);
        Assert.Equal(TimeSpan.FromHours(23), to - from);
        Assert.Equal(DateTimeKind.Utc, from.Kind);
        Assert.Equal(DateTimeKind.Utc, to.Kind);

        // ...and back at 02:00 on 2026-11-01: 25 hours.
        var (fallFrom, fallTo) = clock.DayRange(Rooftop, new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 1));
        Assert.Equal(TimeSpan.FromHours(25), fallTo - fallFrom);

        // A multi-day range spans whole local days, inclusive of the last.
        var (weekFrom, weekTo) = clock.DayRange(Rooftop, new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 8));
        Assert.Equal(new DateTime(2026, 3, 2, 5, 0, 0, DateTimeKind.Utc), weekFrom);
        Assert.Equal(TimeSpan.FromHours(7 * 24 - 1), weekTo - weekFrom);
    }

    [Fact]
    public void Rooftop_zone_overrides_tenant_zone()
    {
        // R13: tenant "Eastern Standard Time", rooftop B "Pacific Standard Time"; any other rooftop falls back to the tenant row.
        var b = Guid.NewGuid();
        var clock = new RooftopClock(new FakeSettings("Eastern Standard Time", new() { [b] = "Pacific Standard Time" }), new FixedTenant(Tenant));
        var day = new DateOnly(2026, 3, 8);

        Assert.Equal((new DateTime(2026, 3, 8, 5, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 9, 4, 0, 0, DateTimeKind.Utc)), clock.DayRange(Rooftop, day, day));
        Assert.Equal((new DateTime(2026, 3, 8, 8, 0, 0, DateTimeKind.Utc), new DateTime(2026, 3, 9, 7, 0, 0, DateTimeKind.Utc)), clock.DayRange(b, day, day));

        var utc = new DateTime(2026, 7, 1, 18, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new DateTime(2026, 7, 1, 14, 0, 0), clock.ToLocal(Rooftop, utc));
        Assert.Equal(new DateTime(2026, 7, 1, 11, 0, 0), clock.ToLocal(b, utc));
    }

    [Fact]
    public void Rooftop_zone_without_tenant_zone_still_resolves()
    {
        var b = Guid.NewGuid();
        var clock = new RooftopClock(new FakeSettings(null, new() { [b] = "Pacific Standard Time" }), new FixedTenant(Tenant));
        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time").BaseUtcOffset, clock.ZoneFor(b).BaseUtcOffset);
        Assert.Throws<InvalidOperationException>(() => clock.ZoneFor(Rooftop));
    }

    [Fact]
    public void Day_range_starts_after_a_gap_at_local_midnight()
    {
        // Chile ("Pacific SA Standard Time") moved its clocks forward at 24:00 on 2022-09-10, so 2022-09-11 00:00 never
        // happened locally: the day starts at 01:00 local (-03:00), 04:00 UTC.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Pacific SA Standard Time");
        var (from, _) = RooftopClock.DayRange(zone, new DateOnly(2022, 9, 11), new DateOnly(2022, 9, 11));
        Assert.Equal(new DateTime(2022, 9, 11, 4, 0, 0, DateTimeKind.Utc), from);
    }

    [Fact]
    public void Day_range_rejects_reversed_dates() =>
        Assert.Throws<ArgumentException>(() => Clock("Eastern Standard Time").DayRange(Rooftop, new DateOnly(2026, 3, 9), new DateOnly(2026, 3, 8)));

    [Fact]
    public void To_local_converts_across_dst()
    {
        var clock = Clock("Eastern Standard Time");
        Assert.Equal(new DateTime(2026, 3, 8, 1, 30, 0), clock.ToLocal(Rooftop, new DateTime(2026, 3, 8, 6, 30, 0, DateTimeKind.Utc)));
        Assert.Equal(new DateTime(2026, 3, 8, 3, 30, 0), clock.ToLocal(Rooftop, new DateTime(2026, 3, 8, 7, 30, 0, DateTimeKind.Utc)));
        Assert.Throws<ArgumentException>(() => clock.ToLocal(Rooftop, new DateTime(2026, 3, 8, 7, 30, 0, DateTimeKind.Local)));
    }

    [Fact]
    public void Zone_comes_from_the_tenant_setting_through_the_cache()
    {
        var settings = new FakeSettings("Pacific Standard Time");
        var clock = Clock(null, settings);
        Assert.Equal(TimeZoneInfo.FindSystemTimeZoneById("Pacific Standard Time").BaseUtcOffset, clock.ZoneFor(Rooftop).BaseUtcOffset);
        clock.ZoneFor(Guid.NewGuid());
        Assert.All(settings.Requests, t => Assert.Equal(Tenant, t));
        Assert.NotEmpty(settings.Requests);
    }

    [Fact]
    public void Missing_or_unknown_zone_fails_loudly()
    {
        Assert.Throws<InvalidOperationException>(() => Clock(null).ZoneFor(Rooftop));
        Assert.Throws<InvalidOperationException>(() => Clock("Mars/Olympus_Mons").ZoneFor(Rooftop));
        Assert.Throws<InvalidOperationException>(() => new RooftopClock(new FakeSettings("UTC"), new FixedTenant(null)).ZoneFor(Rooftop));
    }

    [Fact]
    public async Task Try_zone_is_null_when_neither_the_store_nor_the_dealership_has_a_zone()
    {
        Assert.Null(await Clock(null).TryZoneForAsync(Rooftop, CancellationToken.None));
        Assert.Null(await Clock("   ").TryZoneForAsync(Rooftop, CancellationToken.None));

        // The same resolution as ZoneFor: the store's own value first, then the dealership's.
        var b = Guid.NewGuid();
        var clock = new RooftopClock(new FakeSettings(null, new() { [b] = "Pacific Standard Time" }), new FixedTenant(Tenant));
        Assert.Equal(clock.ZoneFor(b), await clock.TryZoneForAsync(b, CancellationToken.None));
        Assert.Null(await clock.TryZoneForAsync(Rooftop, CancellationToken.None));
    }

    [Fact]
    public async Task Try_zone_is_null_when_the_value_is_not_a_known_zone()
    {
        Assert.Null(await Clock("Mars/Olympus_Mons").TryZoneForAsync(Rooftop, CancellationToken.None));

        // An unknown value at the store does not fall back to the dealership's zone (as ZoneFor, which throws).
        var b = Guid.NewGuid();
        var clock = new RooftopClock(new FakeSettings("Eastern Standard Time", new() { [b] = "Mars Standard Time" }), new FixedTenant(Tenant));
        Assert.Null(await clock.TryZoneForAsync(b, CancellationToken.None));
        Assert.Throws<InvalidOperationException>(() => clock.ZoneFor(b));
        Assert.Equal(clock.ZoneFor(Rooftop), await clock.TryZoneForAsync(Rooftop, CancellationToken.None));
    }

    internal sealed class FakeSettings(string? zone, Dictionary<Guid, string>? rooftopZones = null) : ITenantSettingsCache
    {
        public List<Guid> Requests { get; } = [];

        public Task<TenantSettingsSnapshot> GetAsync(Guid tenantId, CancellationToken ct)
        {
            Requests.Add(tenantId);
            var settings = zone is null ? new Dictionary<string, string>() : new Dictionary<string, string> { [RooftopClock.SettingKey] = zone };
            var rooftops = (rooftopZones ?? []).ToDictionary(
                kv => kv.Key, kv => (IReadOnlyDictionary<string, string>)new Dictionary<string, string> { [RooftopClock.SettingKey] = kv.Value });
            return Task.FromResult(new TenantSettingsSnapshot(TenantStatus.Active, settings, [], rooftops));
        }

        public Task InvalidateAsync(Guid tenantId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed record FixedTenant(Guid? TenantId) : ITenantContext
    {
        public Guid? UserId => null;
    }
}
