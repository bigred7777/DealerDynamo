using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// One recipient of a campaign, snapshotted when the campaign starts sending. Pending while it has no <see cref="CampaignSend"/> row.
/// </summary>
public class CampaignAudience : TenantEntity, ISoftDeletable
{
    public Guid CampaignId { get; set; }
    public Guid CustomerId { get; set; }
    /// <summary>Set when quiet hours deferred this recipient: it is not picked again before this instant (UTC).</summary>
    public DateTime? NotBefore { get; set; }
    public bool IsDeleted { get; set; }
}

public class CampaignAudienceConfiguration : IEntityTypeConfiguration<CampaignAudience>
{
    public void Configure(EntityTypeBuilder<CampaignAudience> b)
    {
        b.ToTable("CampaignAudience", "crm");
        b.Property(x => x.NotBefore).HasColumnType("datetime2(3)");
        b.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.CustomerId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
