using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>Rooftops served by a site (the only link for a group site; optional extra for a single-rooftop site).</summary>
public class SiteRooftop : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public Guid RooftopId { get; set; }
    public bool IsDeleted { get; set; }
}

public class SiteRooftopConfiguration : IEntityTypeConfiguration<SiteRooftop>
{
    public void Configure(EntityTypeBuilder<SiteRooftop> b)
    {
        b.ToTable("SiteRooftop", "web");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.RooftopId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
