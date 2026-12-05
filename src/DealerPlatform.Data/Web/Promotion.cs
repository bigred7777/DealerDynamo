using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>A promotion shown on the site, optionally displaying an OEM incentive program.</summary>
public class Promotion : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public Guid? IncentiveProgramId { get; set; }
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class PromotionConfiguration : IEntityTypeConfiguration<Promotion>
{
    public void Configure(EntityTypeBuilder<Promotion> b)
    {
        b.ToTable("Promotion", "web", t => t.HasCheckConstraint("CK_Promotion_Dates", "[StartsAt] IS NULL OR [EndsAt] IS NULL OR [EndsAt] >= [StartsAt]"));
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.StartsAt).HasColumnType("datetime2(3)");
        b.Property(x => x.EndsAt).HasColumnType("datetime2(3)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasOne<IncentiveProgram>().WithMany().HasForeignKey(x => x.IncentiveProgramId);
    }
}
