using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// Tuning of the campaign send job (Plan 3 Task 16 fix rounds 1-2), section <c>Crm:Campaigns</c>. <see cref="BatchTimeBudget"/>: how long one
/// run keeps sending before it stops and reschedules itself (always after at least one recipient), well inside the scheduler's lease
/// (2 min by default, minus its margin), so a slow batch is never cancelled half-way and retried. <see cref="BatchSize"/> (Plan 4 Task 14): the
/// most recipients one run attempts. An SMS run attempts fewer: at most the brand's throughput per minute and the dealer's
/// <c>sms.campaignRatePerMinute</c> (<see cref="BrandThroughput"/>), and the next SMS run is <see cref="SmsNextBatchDelay"/> later.
/// </summary>
public sealed class CampaignSendOptions
{
    public const string SectionName = "Crm:Campaigns";
    public const string BatchTimeBudgetKey = SectionName + ":" + nameof(BatchTimeBudget);
    public const string BatchSizeKey = SectionName + ":" + nameof(BatchSize);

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

    /// <exception cref="InvalidOperationException">A value is out of range (the message names the setting, not the value).</exception>
    public void Validate()
    {
        if (BatchTimeBudget <= TimeSpan.Zero || BatchTimeBudget > TimeSpan.FromMinutes(10))
            throw new InvalidOperationException($"Setting '{BatchTimeBudgetKey}' must be a positive time span of at most 10 minutes.");
        if (BatchSize is < 1 or > MaxBatchSize)
            throw new InvalidOperationException($"Setting '{BatchSizeKey}' must be a whole number from 1 to {MaxBatchSize}.");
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

        var options = new CampaignSendOptions { BatchTimeBudget = budget, BatchSize = size };
        options.Validate();
        return options;
    }
}
