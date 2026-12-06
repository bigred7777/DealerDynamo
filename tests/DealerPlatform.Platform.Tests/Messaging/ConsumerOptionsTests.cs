using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Workers;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Platform.Tests.Messaging;

/// <summary>
/// Final review: <c>Consumers:RetryDelays</c> replaces the defaults instead of being appended to them, and the consumer settings are
/// range-checked at startup with messages that name the setting, never its value.
/// </summary>
public sealed class ConsumerOptionsTests
{
    private static ConsumerOptions Bind(Dictionary<string, string?> values) =>
        ConsumerOptionsConfiguration.Bind(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    [Fact]
    public void Configured_retry_delays_replace_the_defaults()
    {
        var options = Bind(new() { ["Consumers:RetryDelays:0"] = "00:00:01", ["Consumers:RetryDelays:1"] = "00:00:02", ["Consumers:Prefetch"] = "4" });
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], options.RetryDelays);
        Assert.Equal(4, options.Prefetch);
    }

    [Fact]
    public void Without_configuration_the_defaults_stay()
    {
        var options = Bind([]);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)], options.RetryDelays);
        Assert.Equal(TimeSpan.FromHours(24), options.MaxTransientAge);
    }

    public static TheoryData<string, string, string> Invalid => new()
    {
        { "Consumers:RetryDelays:0", "00:00:00", "Consumers:RetryDelays" },
        { "Consumers:RetryDelays:0", "-00:00:05", "Consumers:RetryDelays" },
        { "Consumers:RetryDelays:0", "1.00:00:01", "Consumers:RetryDelays" },
        { "Consumers:MaxTransientAge", "00:00:00", "Consumers:MaxTransientAge" },
        { "Consumers:MaxTransientAge", "7.00:00:01", "Consumers:MaxTransientAge" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Out_of_range_values_fail_at_startup_without_the_value(string key, string value, string setting)
    {
        var e = Assert.Throws<InvalidOperationException>(() => Bind(new() { [key] = value }));
        Assert.Contains($"'{setting}'", e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(value, e.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void At_most_ten_retry_delays()
    {
        var ten = Enumerable.Range(0, 10).ToDictionary(i => $"Consumers:RetryDelays:{i}", _ => (string?)"00:00:01");
        Assert.Equal(10, Bind(ten).RetryDelays.Count);
        ten["Consumers:RetryDelays:10"] = "00:00:01";
        var e = Assert.Throws<InvalidOperationException>(() => Bind(ten));
        Assert.Contains("'Consumers:RetryDelays'", e.Message, StringComparison.Ordinal);
        Assert.Equal(TimeSpan.FromDays(7), Bind(new() { ["Consumers:MaxTransientAge"] = "7.00:00:00" }).MaxTransientAge);
        Assert.Equal(TimeSpan.FromDays(1), Bind(new() { ["Consumers:RetryDelays:0"] = "1.00:00:00" }).RetryDelays[0]);
    }
}
