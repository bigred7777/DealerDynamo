using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// The outcome for one campaign recipient (at most one per campaign and customer, unique). Written in the same transaction as the
/// queued message, so a rerun never sends twice.
/// </summary>
public class CampaignSend : TenantEntity, ISoftDeletable
{
    public Guid CampaignId { get; set; }
    public Guid CustomerId { get; set; }
    public ContactChannel Channel { get; set; }
    public CampaignSendStatus Status { get; set; }
    public DateTime? SentAt { get; set; }
    /// <summary>
    /// Plan 4 Task 14 fix round 1: when the campaign job wrote this row (the job's clock), for every status. SMS pacing counts the rows of the last
    /// 60 s per brand unit against its throughput. Null on rows written before it existed.
    /// </summary>
    public DateTime? AttemptedAt { get; set; }
    /// <summary>The queued <see cref="Message"/> (Sent only).</summary>
    public Guid? MessageId { get; set; }
    public string? ProviderMessageId { get; set; }
    /// <summary>The reason slug for <c>Skipped</c> and <c>Failed</c> (for example <c>no-contact</c>, <c>sms-no-optin</c>); never personal data.</summary>
    public string? Error { get; set; }
    /// <summary>
    /// Sent only (final review M8): hex SHA-256 of the campaign id, the channel and the normalised contact point, so a campaign sends at
    /// most once per address or number even when customers share it (unique per campaign). Not reversible to the point without the
    /// point itself; never the point.
    /// </summary>
    public string? ContactHash { get; set; }
    public bool IsDeleted { get; set; }
}

public class CampaignSendConfiguration : IEntityTypeConfiguration<CampaignSend>
{
    public void Configure(EntityTypeBuilder<CampaignSend> b)
    {
        b.ToTable("CampaignSend", "crm");
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.Property(x => x.AttemptedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.Error).HasMaxLength(500);
        b.Property(x => x.ContactHash).HasMaxLength(64).IsUnicode(false);
        b.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId);
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.Status });
        // Plan 4 Task 14 fix round 1: the per-brand-unit pacing count (a tenant's SMS rows of the last 60 s, joined to their campaign's rooftop).
        b.HasIndex(x => new { x.TenantId, x.Channel, x.AttemptedAt }, "IX_CampaignSend_Pacing").IncludeProperties(x => x.CampaignId)
            .HasFilter("[AttemptedAt] IS NOT NULL AND [IsDeleted] = 0");
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.CustomerId }, "UX_CampaignSend_Campaign_Customer").IsUnique().HasFilter("[IsDeleted] = 0");
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.ContactHash }, "UX_CampaignSend_Campaign_Contact").IsUnique()
            .HasFilter("[ContactHash] IS NOT NULL AND [IsDeleted] = 0");
    }
}
