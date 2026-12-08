using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Messaging.Sending;

/// <summary>The two-phase send's settings (<c>Crm:Sending</c>, Plan 4 Tasks 1 and 2).</summary>
public sealed class SendOptions
{
    public const string SectionName = "Crm:Sending";
    public const string LeaseDurationKey = SectionName + ":" + nameof(LeaseDuration);
    public const string LookupGraceKey = SectionName + ":" + nameof(LookupGrace);
    public const string MaxAttemptsKey = SectionName + ":" + nameof(MaxAttempts);

    /// <summary>
    /// The shortest validity period an SMS is handed to the provider with (global constraint, spec 7.1): with less time left before the
    /// recipient's quiet hours the send is deferred instead (Plan 4 Task 9).
    /// </summary>
    public static readonly TimeSpan MinValidityPeriod = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a claim may take to record its outcome (<see cref="Data.Crm.Message.SendLeaseUntil"/> = claim time + this). 1 minute to
    /// 1 hour. Default 5 minutes.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long past the lease the send reaper keeps waiting for a callback or a definite lookup answer (Task 2, spec 7.1): after
    /// <c>SendLeaseUntil</c> + this, NotFound requeues a message and anything else unresolved fails it (<c>send-outcome-unknown</c>). It is
    /// also the end of the lookup window. 1 minute to 24 hours. Default 10 minutes.
    /// </summary>
    public TimeSpan LookupGrace { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The most claims (provider calls) one message or system text may have (Task 2 fix round 1, M3): a requeue (the reaper's NotFound or a
    /// Transient outcome) of an attempt at or past this fails it instead (<c>send-attempts-exhausted</c>). 1 to 20. Default 3.
    /// </summary>
    public int MaxAttempts { get; init; } = 3;

    /// <exception cref="InvalidOperationException">A value is out of range (the message names the setting, not the value).</exception>
    public void Validate()
    {
        // Final fix wave (F4): at least a minute each, so a claim always leaves room for the provider call (MessageSender.PreSendLeaseMargin)
        // and the reaper's lookup window is never empty.
        if (LeaseDuration < TimeSpan.FromMinutes(1) || LeaseDuration > TimeSpan.FromHours(1))
            throw new InvalidOperationException($"Setting '{LeaseDurationKey}' must be a time span from 1 minute to 1 hour.");
        if (LookupGrace < TimeSpan.FromMinutes(1) || LookupGrace > TimeSpan.FromHours(24))
            throw new InvalidOperationException($"Setting '{LookupGraceKey}' must be a time span from 1 minute to 24 hours.");
        if (MaxAttempts is < 1 or > 20)
            throw new InvalidOperationException($"Setting '{MaxAttemptsKey}' must be a whole number from 1 to 20.");
    }

    /// <summary>Reads and validates <c>Crm:Sending</c>; unset values keep their defaults.</summary>
    /// <exception cref="InvalidOperationException">A value is not a time span or is out of range.</exception>
    public static SendOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var defaults = new SendOptions();
        var options = new SendOptions
        {
            LeaseDuration = Read(configuration, LeaseDurationKey) ?? defaults.LeaseDuration,
            LookupGrace = Read(configuration, LookupGraceKey) ?? defaults.LookupGrace,
            MaxAttempts = ReadInt(configuration, MaxAttemptsKey) ?? defaults.MaxAttempts,
        };
        options.Validate();
        return options;
    }

    private static int? ReadInt(IConfiguration configuration, string key)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value))
            throw new InvalidOperationException($"Setting '{key}' must be a whole number.");
        return value;
    }

    private static TimeSpan? Read(IConfiguration configuration, string key)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var value))
            throw new InvalidOperationException($"Setting '{key}' must be a time span (hh:mm:ss).");
        return value;
    }
}
