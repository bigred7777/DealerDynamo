namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// Tuning of the campaign send job (Plan 3 Task 16 fix round 1). <see cref="BatchTimeBudget"/>: how long one run keeps sending before it
/// stops and reschedules itself (always after at least one recipient), well inside the scheduler's lease (2 min by default, minus its
/// margin), so a slow batch is never cancelled half-way and retried. At most <c>CampaignSendJobHandler.BatchSize</c> recipients per run either way.
/// </summary>
public sealed class CampaignSendOptions
{
    public TimeSpan BatchTimeBudget { get; init; } = TimeSpan.FromSeconds(20);
}
