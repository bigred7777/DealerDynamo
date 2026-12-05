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
}
