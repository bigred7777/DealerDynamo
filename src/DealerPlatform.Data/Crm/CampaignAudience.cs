using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CampaignAudience : TenantEntity, ISoftDeletable
{
    public Guid CampaignId { get; set; }
    public Guid CustomerId { get; set; }
    public bool IsDeleted { get; set; }
}

public class CampaignAudienceConfiguration : IEntityTypeConfiguration<CampaignAudience>
{
    public void Configure(EntityTypeBuilder<CampaignAudience> b)
    {
        b.ToTable("CampaignAudience", "crm");
        b.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.CustomerId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
