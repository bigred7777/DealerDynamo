namespace DealerPlatform.Testing;

/// <summary>
/// Wall-clock time plus an offset that tests advance. Real time keeps flowing (TOTP codes, Redis TTLs and SQL clocks stay
/// meaningful); <see cref="Advance"/> jumps the host's notion of "now" forward without sleeping.
/// </summary>
public sealed class ShiftableTimeProvider : TimeProvider
{
    private long _offsetTicks;

    public TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;
}
