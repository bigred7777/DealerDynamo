using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class CampaignSend : TenantEntity, ISoftDeletable
{
    public Guid CampaignId { get; set; }
    public Guid CustomerId { get; set; }
    public ContactChannel Channel { get; set; }
    public DeliveryStatus Status { get; set; }
    public DateTime? SentAt { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? Error { get; set; }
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
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.Error).HasMaxLength(500);
        b.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.CampaignId, x.Status });
    }
}
