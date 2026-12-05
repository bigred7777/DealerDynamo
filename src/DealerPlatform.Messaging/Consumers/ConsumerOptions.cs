namespace DealerPlatform.Messaging.Consumers;

public sealed class ConsumerOptions
{
    public const string SectionName = "Consumers";

    /// <summary>Unacknowledged messages per consumer channel.</summary>
    public ushort Prefetch { get; set; } = 16;

    /// <summary>Delay before each retry; the number of entries is the number of retries before parking.</summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5)];
}
