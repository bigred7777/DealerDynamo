namespace DealerPlatform.Workers.Scheduling;

/// <summary>Configuration section <c>Scheduler</c> of <see cref="SchedulerHost"/>.</summary>
public sealed class SchedulerOptions
{
    public const string SectionName = "Scheduler";

    /// <summary>Idle wait between claims when the last batch was not full.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Jobs claimed per batch (1-1000).</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>How long a claim holds a job before another worker may claim it again (whole seconds, 1 s - 1 h).</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Safety margin kept before a claim's lease ends: a job's run is cancelled this long before the end of the lease its batch was
    /// claimed with (measured from just before the claim, on the host's clock).
    /// </summary>
    public TimeSpan LeaseMargin { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A job is started only if at least this much of its lease (after <see cref="LeaseMargin"/>) is left; otherwise it is released.</summary>
    public TimeSpan MinimumRunTime { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a job may keep failing transiently (1205, dropped connection, timeout) and be released without counting the attempt,
    /// measured from its DueAt (a release leaves DueAt unchanged) to the claim, both on the database clock. Past it a transient failure
    /// counts like any other (backoff, given up at the 10th). Positive, at most 1 day.
    /// </summary>
    public TimeSpan MaxTransientAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <exception cref="InvalidOperationException">A value is out of range.</exception>
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(PollInterval)}' must be positive.");
        if (BatchSize is < 1 or > 1000)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(BatchSize)}' must be 1-1000.");
        if (LeaseDuration < TimeSpan.FromSeconds(1) || LeaseDuration > TimeSpan.FromHours(1))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(LeaseDuration)}' must be between 1 second and 1 hour.");
        if (LeaseMargin < TimeSpan.Zero)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(LeaseMargin)}' must not be negative.");
        if (MinimumRunTime <= TimeSpan.Zero)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(MinimumRunTime)}' must be positive.");
        if (MaxTransientAge <= TimeSpan.Zero || MaxTransientAge > TimeSpan.FromDays(1))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(MaxTransientAge)}' must be positive and at most 1 day.");
        if (LeaseMargin + MinimumRunTime >= LeaseDuration)
            throw new InvalidOperationException(
                $"Settings '{SectionName}:{nameof(LeaseMargin)}' + '{SectionName}:{nameof(MinimumRunTime)}' must be shorter than '{SectionName}:{nameof(LeaseDuration)}'.");
    }
}
