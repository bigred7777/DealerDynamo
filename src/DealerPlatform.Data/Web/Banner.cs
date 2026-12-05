using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>Homepage slide.</summary>
public class Banner : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Title { get; set; } = "";
    public string? ImageUrl { get; set; }
    public string? LinkUrl { get; set; }
    public int SortOrder { get; set; }
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class BannerConfiguration : IEntityTypeConfiguration<Banner>
{
    public void Configure(EntityTypeBuilder<Banner> b)
    {
        b.ToTable("Banner", "web", t => t.HasCheckConstraint("CK_Banner_Dates", "[StartsAt] IS NULL OR [EndsAt] IS NULL OR [EndsAt] >= [StartsAt]"));
        b.Property(x => x.ImageUrl).HasMaxLength(500);
        b.Property(x => x.LinkUrl).HasMaxLength(500);
        b.Property(x => x.StartsAt).HasColumnType("datetime2(3)");
        b.Property(x => x.EndsAt).HasColumnType("datetime2(3)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
    }
}
