using DealerPlatform.Crm.Contracts;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>
/// User decision Q1, fix round 1 (I1): a campaign records <see cref="CampaignSendStatus.Sent"/> when it queues a message, and the sending gate
/// is checked again when the message is claimed. When the gate fails a <c>Marketing</c> message there (the provider is never called), its
/// <see cref="CampaignSend"/> row is given back in the claim's transaction, so the recipient is pending again and the campaign sends to them
/// when the gate reopens (no duplicate is possible: nothing reached the provider, and the failed message is never resent).
/// <list type="bullet">
/// <item>The row (found by <see cref="CampaignSend.MessageId"/>, status Sent) is soft-deleted; the unique indexes on (campaign, customer) and
/// (campaign, contact) are filtered on <c>IsDeleted = 0</c>, and the send job's pending query reads through the soft-delete filter, so the
/// recipient counts as pending again.</item>
/// <item>The campaign row is taken with UPDLOCK (as the send job and <see cref="CampaignService"/> do), so concurrent releases serialise.
/// <c>Scheduled</c> / <c>Sending</c>: released (its job exists). <c>Sent</c> (it finished while the message was in flight): released, set back to
/// <c>Sending</c> and its job scheduled now; a second release sees <c>Sending</c> and only releases (idempotent). <c>Cancelled</c>, or the
/// campaign deleted: not released (nothing would send); the row becomes <c>Failed</c> with the gate's reason, so it no longer claims a send.</item>
/// </list>
/// Logs ids and reason slugs only.
/// </summary>
public static partial class CampaignRelease
{
    /// <summary>
    /// Gives the campaign recipient of <paramref name="messageId"/> back, if any (see the type). True when a recipient was released (pending
    /// again); false when the message was not a campaign send, or its campaign is cancelled or deleted.
    /// </summary>
    public static async Task<bool> ReleaseAsync(PlatformDbContext db, Guid messageId, string reason, DateTime now, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var row = await db.Set<CampaignSend>().SingleOrDefaultAsync(s => s.MessageId == messageId && s.Status == CampaignSendStatus.Sent, ct);
        if (row is null)
            return false;

        var campaign = await db.Set<Campaign>()
            .FromSql($"SELECT * FROM crm.Campaign WITH (UPDLOCK, ROWLOCK) WHERE Id = {row.CampaignId}")
            .SingleOrDefaultAsync(ct);
        if (campaign is not { Status: CampaignStatus.Scheduled or CampaignStatus.Sending or CampaignStatus.Sent })
        {
            row.Status = CampaignSendStatus.Failed;
            row.Error = reason;
            row.SentAt = null;
            LogNotReleased(logger, row.CampaignId, messageId, reason);
            return false;
        }

        db.Remove(row);
        if (campaign.Status == CampaignStatus.Sent)
        {
            campaign.Status = CampaignStatus.Sending;
            await new SqlJobScheduler(db).ScheduleAsync(CrmEvents.CampaignSendJob, campaign.Id, now, ct);
            LogReopened(logger, campaign.Id, messageId, reason);
        }
        else
            LogReleased(logger, campaign.Id, messageId, reason);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId}: message {MessageId} was failed by the sending gate ({Reason}) at its claim; the recipient is pending again.")]
    private static partial void LogReleased(ILogger logger, Guid campaignId, Guid messageId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Campaign {CampaignId}: message {MessageId} was failed by the sending gate ({Reason}) at its claim after the campaign finished; the recipient is pending again and the campaign is Sending again.")]
    private static partial void LogReopened(ILogger logger, Guid campaignId, Guid messageId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {CampaignId}: message {MessageId} was failed by the sending gate ({Reason}) at its claim; the campaign is cancelled or deleted, so the recipient is recorded Failed.")]
    private static partial void LogNotReleased(ILogger logger, Guid campaignId, Guid messageId, string reason);
}
