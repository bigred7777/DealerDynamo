using DealerPlatform.Messaging.Consumers;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Workers;

/// <summary>
/// Reads <c>Consumers</c> into <see cref="ConsumerOptions"/>. The configuration binder appends a configured list to the property's
/// existing (default) entries, so <c>Consumers:RetryDelays</c> would silently become the three defaults plus the configured ones; here
/// the configured list replaces the defaults (final review). Validated (<see cref="ConsumerOptions.Validate"/>).
/// </summary>
public static class ConsumerOptionsConfiguration
{
    public static ConsumerOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new ConsumerOptions();
        Bind(configuration, options);
        return options;
    }

    public static void Bind(IConfiguration configuration, ConsumerOptions options)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(options);
        var section = configuration.GetSection(ConsumerOptions.SectionName);
        section.Bind(options);
        var delays = section.GetSection(nameof(ConsumerOptions.RetryDelays));
        if (delays.GetChildren().Any())
            options.RetryDelays = delays.Get<List<TimeSpan>>() ?? [];
        options.Validate();
    }
}
