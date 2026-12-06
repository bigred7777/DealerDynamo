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

    /// <exception cref="InvalidOperationException">A value is out of range.</exception>
    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(PollInterval)}' must be positive.");
        if (BatchSize is < 1 or > 1000)
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(BatchSize)}' must be 1-1000.");
        if (LeaseDuration < TimeSpan.FromSeconds(1) || LeaseDuration > TimeSpan.FromHours(1))
            throw new InvalidOperationException($"Setting '{SectionName}:{nameof(LeaseDuration)}' must be between 1 second and 1 hour.");
    }
}
