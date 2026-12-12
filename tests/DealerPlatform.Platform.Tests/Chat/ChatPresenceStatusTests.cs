using System.Globalization;
using DealerPlatform.Api.Chat;

namespace DealerPlatform.Platform.Tests.Chat;

/// <summary>
/// Chat plan Task 3 fix round 1: the status a stored value shows (<see cref="ChatPresence.StatusOf"/>), at its boundaries. The value is
/// <c>{lastHeartbeatMs}|{lastActiveMs}</c>; Online while the last active heartbeat is under 75 s old, Away while any heartbeat is under 150 s
/// old, else Offline; a stamp ahead of the reader's clock counts as written now.
/// </summary>
public sealed class ChatPresenceStatusTests
{
    private static readonly DateTimeOffset Written = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);

    private static string Value(DateTimeOffset seen, DateTimeOffset? active) =>
        string.Create(CultureInfo.InvariantCulture, $"{seen.ToUnixTimeMilliseconds()}|{active?.ToUnixTimeMilliseconds() ?? 0}");

    private static ChatStatus At(string? value, TimeSpan after) => ChatPresence.StatusOf(value, Written + after);

    [Fact]
    public void Online_ends_at_exactly_75_seconds_after_the_last_active_heartbeat()
    {
        var active = Value(Written, Written);
        Assert.Equal(ChatStatus.Online, At(active, TimeSpan.Zero));
        Assert.Equal(ChatStatus.Online, At(active, TimeSpan.FromMilliseconds(74_999)));
        Assert.Equal(ChatStatus.Away, At(active, TimeSpan.FromSeconds(75)));
        Assert.Equal(ChatStatus.Away, At(active, TimeSpan.FromMilliseconds(149_999)));
        Assert.Equal(ChatStatus.Offline, At(active, TimeSpan.FromSeconds(150)));
    }

    [Fact]
    public void Away_ends_at_exactly_150_seconds_after_the_last_heartbeat()
    {
        var away = Value(Written, null); // never active
        Assert.Equal(ChatStatus.Away, At(away, TimeSpan.Zero));
        Assert.Equal(ChatStatus.Away, At(away, TimeSpan.FromMilliseconds(149_999)));
        Assert.Equal(ChatStatus.Offline, At(away, TimeSpan.FromSeconds(150)));

        // An away heartbeat after an older active one: Away once the active one is 75 s old, Offline 150 s after the away one.
        var later = Value(Written + TimeSpan.FromSeconds(60), Written);
        Assert.Equal(ChatStatus.Online, At(later, TimeSpan.FromMilliseconds(74_999)));
        Assert.Equal(ChatStatus.Away, At(later, TimeSpan.FromSeconds(75)));
        Assert.Equal(ChatStatus.Away, At(later, TimeSpan.FromMilliseconds(209_999)));
        Assert.Equal(ChatStatus.Offline, At(later, TimeSpan.FromSeconds(210)));
    }

    [Fact]
    public void A_stamp_ahead_of_the_reader_counts_as_written_now()
    {
        // Within the slack: another host's clock a little ahead.
        var ahead = Written + TimeSpan.FromSeconds(3);
        Assert.True(TimeSpan.FromSeconds(3) < ChatPresence.FutureSlack);
        Assert.Equal(ChatStatus.Online, At(Value(ahead, ahead), TimeSpan.Zero));
        Assert.Equal(ChatStatus.Away, At(Value(ahead, null), TimeSpan.Zero));

        // Far ahead: read as now (the next heartbeat's write replaces it with the writer's clock).
        var far = Written + TimeSpan.FromHours(1);
        Assert.Equal(ChatStatus.Online, At(Value(far, far), TimeSpan.Zero));
        Assert.Equal(ChatStatus.Away, At(Value(far, null), TimeSpan.Zero));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("1765267200000")]          // one stamp, no separator
    [InlineData("a|1765267200000")]        // an older shape: state letter and one stamp
    [InlineData("1765267200000|")]
    [InlineData("|1765267200000")]
    [InlineData("-5|-5")]
    [InlineData("1765267200000|1765267200000|1")]
    [InlineData("99999999999999999999|0")]  // beyond a long
    [InlineData("9223372036854775807|0")]   // beyond any date
    public void An_unreadable_value_is_offline(string? value) =>
        Assert.Equal(ChatStatus.Offline, ChatPresence.StatusOf(value, Written));
}
