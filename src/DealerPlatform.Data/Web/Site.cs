using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>A dealer website. <see cref="RooftopId"/> null means a group site shared by the rooftops listed in <see cref="SiteRooftop"/>.</summary>
public class Site : TenantEntity, ISoftDeletable
{
    public Guid? RooftopId { get; set; }
    public string Name { get; set; } = "";
    public SiteStatus Status { get; set; }
    public Guid ThemeId { get; set; }
    public string DefaultLocale { get; set; } = "en-US";
    public bool IsDeleted { get; set; }
}

public class SiteConfiguration : IEntityTypeConfiguration<Site>
{
    public void Configure(EntityTypeBuilder<Site> b)
    {
        b.ToTable("Site", "web", t => t.HasTrigger("trg_Site_Route")); // retires/restores hostname routes when IsDeleted flips
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.DefaultLocale).HasMaxLength(16);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Theme>().WithMany().HasForeignKey(x => x.ThemeId);
    }
}
