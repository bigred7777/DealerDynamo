using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// Tuning of the campaign send job (Plan 3 Task 16 fix rounds 1-2), section <c>Crm:Campaigns</c>. <see cref="BatchTimeBudget"/>: how long one
/// run keeps sending before it stops and reschedules itself (always after at least one recipient), well inside the scheduler's lease
/// (2 min by default, minus its margin), so a slow batch is never cancelled half-way and retried. At most
/// <c>CampaignSendJobHandler.BatchSize</c> recipients per run either way.
/// </summary>
public sealed class CampaignSendOptions
{
    public const string SectionName = "Crm:Campaigns";
    public const string BatchTimeBudgetKey = SectionName + ":" + nameof(BatchTimeBudget);

    /// <summary>Positive, at most 10 minutes. Default 20 s.</summary>
    public TimeSpan BatchTimeBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <exception cref="InvalidOperationException">A value is out of range (the message names the setting, not the value).</exception>
    public void Validate()
    {
        if (BatchTimeBudget <= TimeSpan.Zero || BatchTimeBudget > TimeSpan.FromMinutes(10))
            throw new InvalidOperationException($"Setting '{BatchTimeBudgetKey}' must be a positive time span of at most 10 minutes.");
    }

    /// <summary>Reads and validates <c>Crm:Campaigns</c>; unset values keep their defaults.</summary>
    /// <exception cref="InvalidOperationException">A value is not a time span or is out of range.</exception>
    public static CampaignSendOptions From(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var options = new CampaignSendOptions();
        var raw = configuration[BatchTimeBudgetKey];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            if (!TimeSpan.TryParse(raw, CultureInfo.InvariantCulture, out var budget))
                throw new InvalidOperationException($"Setting '{BatchTimeBudgetKey}' must be a time span (hh:mm:ss).");
            options = new CampaignSendOptions { BatchTimeBudget = budget };
        }

        options.Validate();
        return options;
    }
}
