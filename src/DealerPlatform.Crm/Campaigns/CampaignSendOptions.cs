using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// Tuning of the campaign send job (Plan 3 Task 16 fix rounds 1-2), section <c>Crm:Campaigns</c>. <see cref="BatchTimeBudget"/>: how long one
/// run keeps sending before it stops and reschedules itself (always after at least one recipient), well inside the scheduler's lease
/// (2 min by default, minus its margin), so a slow batch is never cancelled half-way and retried. <see cref="BatchSize"/> (Plan 4 Task 14): the
/// most recipients one run attempts. An SMS run attempts fewer: at most the brand's throughput per minute and the dealer's
/// <c>sms.campaignRatePerMinute</c> (<see cref="BrandThroughput"/>), and the next SMS run is <see cref="SmsNextBatchDelay"/> later.
/// User decision Q1: <see cref="GateRecheckDelay"/>, how soon a campaign paused by the sending gate checks again, and <see cref="GateMaxWait"/>,
/// how long a continuous block may last before the remaining recipients are skipped with the gate's reason.
/// </summary>
public sealed class CampaignSendOptions
{
    public const string SectionName = "Crm:Campaigns";
    public const string BatchTimeBudgetKey = SectionName + ":" + nameof(BatchTimeBudget);
    public const string BatchSizeKey = SectionName + ":" + nameof(BatchSize);
    public const string GateRecheckDelayKey = SectionName + ":" + nameof(GateRecheckDelay);
    public const string GateMaxWaitKey = SectionName + ":" + nameof(GateMaxWait);

    /// <summary>The default <see cref="GateRecheckDelay"/>.</summary>
    public static readonly TimeSpan DefaultGateRecheckDelay = TimeSpan.FromMinutes(15);

    /// <summary>The default <see cref="GateMaxWait"/>.</summary>
    public static readonly TimeSpan DefaultGateMaxWait = TimeSpan.FromHours(24);

    /// <summary>The default <see cref="BatchSize"/> (Plan 3's fixed 200).</summary>
    public const int DefaultBatchSize = 200;

    /// <summary>The highest <see cref="BatchSize"/> accepted.</summary>
    public const int MaxBatchSize = 1000;

    /// <summary>Plan 4 Task 14 (ruling 3): an SMS campaign's next run, one minute later, so a run's attempts are a per-minute rate.</summary>
    public static readonly TimeSpan SmsNextBatchDelay = TimeSpan.FromSeconds(60);

    /// <summary>Positive, at most 10 minutes. Default 20 s.</summary>
    public TimeSpan BatchTimeBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>1 to <see cref="MaxBatchSize"/>. Default <see cref="DefaultBatchSize"/>.</summary>
    public int BatchSize { get; init; } = DefaultBatchSize;

    /// <summary>
    /// User decision Q1: while the sending gate is closed for the campaign's rooftop, the job writes nothing and runs again this much later.
    /// 1 minute to 6 hours, and shorter than <see cref="GateMaxWait"/>. Default 15 minutes.
    /// </summary>
    public TimeSpan GateRecheckDelay { get; init; } = DefaultGateRecheckDelay;

    /// <summary>
    /// User decision Q1: once the gate has been closed this long without a break (<c>crm.Campaign.GateBlockedSince</c>), the remaining
    /// recipients are skipped with the gate's reason, batch by batch, and the campaign ends <c>Sent</c>. 1 hour to 7 days. Default 24 hours.
    /// Not applied to <c>tenant-inactive</c> (Plan 5 Task 3 fix round 1: no limit while Suspended, at once when Closed).
    /// </summary>
    public TimeSpan GateMaxWait { get; init; } = DefaultGateMaxWait;

    /// <exception cref="InvalidOperationException">A value is out of range (the message names the setting, not the value).</exception>
    public void Validate()
    {
        if (BatchTimeBudget <= TimeSpan.Zero || BatchTimeBudget > TimeSpan.FromMinutes(10))
            throw new InvalidOperationException($"Setting '{BatchTimeBudgetKey}' must be a positive time span of at most 10 minutes.");
        if (BatchSize is < 1 or > MaxBatchSize)
            throw new InvalidOperationException($"Setting '{BatchSizeKey}' must be a whole number from 1 to {MaxBatchSize}.");
        if (GateRecheckDelay < TimeSpan.FromMinutes(1) || GateRecheckDelay > TimeSpan.FromHours(6))
            throw new InvalidOperationException($"Setting '{GateRecheckDelayKey}' must be a time span from 1 minute to 6 hours.");
        if (GateMaxWait < TimeSpan.FromHours(1) || GateMaxWait > TimeSpan.FromDays(7))
            throw new InvalidOperationException($"Setting '{GateMaxWaitKey}' must be a time span from 1 hour to 7 days.");
        if (GateRecheckDelay >= GateMaxWait)
            throw new InvalidOperationException($"Setting '{GateRecheckDelayKey}' must be shorter than '{GateMaxWaitKey}'.");
    }

    /// <summary>Reads and validates <c>Crm:Campaigns</c>; unset values keep their defaults.</summary>
    /// <exception cref="InvalidOperationException">A value is not a time span / whole number, or is out of range.</exception>
    public static CampaignSendOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var budget = TimeSpan.FromSeconds(20);
        var raw = configuration[BatchTimeBudgetKey];
        if (!string.IsNullOrWhiteSpace(raw) && !TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out budget))
            throw new InvalidOperationException($"Setting '{BatchTimeBudgetKey}' must be a time span (hh:mm:ss).");
        var size = DefaultBatchSize;
        var rawSize = configuration[BatchSizeKey];
        if (!string.IsNullOrWhiteSpace(rawSize) && !int.TryParse(rawSize.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out size))
            throw new InvalidOperationException($"Setting '{BatchSizeKey}' must be a whole number from 1 to {MaxBatchSize}.");

        var options = new CampaignSendOptions
        {
            BatchTimeBudget = budget, BatchSize = size,
            GateRecheckDelay = Span(configuration, GateRecheckDelayKey, DefaultGateRecheckDelay, "from 1 minute to 6 hours"),
            GateMaxWait = Span(configuration, GateMaxWaitKey, DefaultGateMaxWait, "from 1 hour to 7 days"),
        };
        options.Validate();
        return options;
    }

    private static TimeSpan Span(IConfiguration configuration, string key, TimeSpan fallback, string range)
    {
        var raw = configuration[key];
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;
        return TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new InvalidOperationException($"Setting '{key}' must be a time span (hh:mm:ss) {range}.");
    }
}
