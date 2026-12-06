namespace DealerPlatform.Messaging.Consumers;

public sealed class ConsumerOptions
{
    public const string SectionName = "Consumers";

    /// <summary>Unacknowledged messages per consumer channel.</summary>
    public ushort Prefetch { get; set; } = 16;

    /// <summary>Max wait for the broker to confirm a retry/parking republish; on timeout the consumer is restarted so the delivery is redelivered.</summary>
    public TimeSpan RepublishConfirmTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Delay before each retry; the number of entries is the number of retries before parking.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)];

    /// <summary>
    /// A message that keeps failing for infrastructure reasons (transient failures do not consume retries) is parked with reason
    /// <c>transient-timeout</c> once its first transient failure is older than this.
    /// </summary>
    public TimeSpan MaxTransientAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Most entries <see cref="RetryDelays"/> may have.</summary>
    public const int MaxRetries = 10;

    /// <summary>
    /// Startup check (final review); messages name the setting, never its value. Each retry delay positive and at most 24 h, at most
    /// <see cref="MaxRetries"/> of them; <see cref="MaxTransientAge"/> positive and at most 7 days.
    /// </summary>
    /// <exception cref="InvalidOperationException">A value is out of range.</exception>
    public void Validate()
    {
        if (RetryDelays is null || RetryDelays.Count > MaxRetries)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(RetryDelays)}' must have at most {MaxRetries} entries.");
        if (RetryDelays.Any(d => d <= TimeSpan.Zero || d > TimeSpan.FromHours(24)))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(RetryDelays)}': every entry must be positive and at most 24 hours.");
        if (MaxTransientAge <= TimeSpan.Zero || MaxTransientAge > TimeSpan.FromDays(7))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(MaxTransientAge)}' must be positive and at most 7 days.");
    }
}
