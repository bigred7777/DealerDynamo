using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>The two-phase send's settings (<c>Crm:Sending</c>, Plan 4 Task 1).</summary>
public sealed class SendOptions
{
    public const string SectionName = "Crm:Sending";
    public const string LeaseDurationKey = SectionName + ":" + nameof(LeaseDuration);

    /// <summary>
    /// How long a claim may take to record its outcome (<see cref="Data.Crm.Message.SendLeaseUntil"/> = claim time + this). Positive, at
    /// most 1 hour. Default 5 minutes.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <exception cref="InvalidOperationException">A value is out of range (the message names the setting, not the value).</exception>
    public void Validate()
    {
        if (LeaseDuration <= TimeSpan.Zero || LeaseDuration > TimeSpan.FromHours(1))
            throw new InvalidOperationException($"Setting '{LeaseDurationKey}' must be a positive time span of at most 1 hour.");
    }

    /// <summary>Reads and validates <c>Crm:Sending</c>; unset values keep their defaults.</summary>
    /// <exception cref="InvalidOperationException">A value is not a time span or is out of range.</exception>
    public static SendOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new SendOptions();
        var raw = configuration[LeaseDurationKey];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var lease))
                throw new InvalidOperationException($"Setting '{LeaseDurationKey}' must be a time span (hh:mm:ss).");
            options = new SendOptions { LeaseDuration = lease };
        }

        options.Validate();
        return options;
    }
}
