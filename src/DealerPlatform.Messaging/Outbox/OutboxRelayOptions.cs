namespace DealerPlatform.Messaging.Outbox;

public sealed class OutboxRelayOptions
{
    public const string SectionName = "OutboxRelay";

    /// <summary>Rows locked and published per transaction.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>Idle wait between polls when nothing was dispatched.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>A row whose Attempts reach this value is no longer selected (poisoned).</summary>
    public int MaxAttempts { get; set; } = 10;
}
