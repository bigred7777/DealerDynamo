using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>A redirect rule (SEO migration from a previous provider).</summary>
public class Redirect : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string FromPath { get; set; } = "";
    public string ToUrl { get; set; } = "";
    public int StatusCode { get; set; } = 301;
    public bool IsDeleted { get; set; }
}

public class RedirectConfiguration : IEntityTypeConfiguration<Redirect>
{
    public void Configure(EntityTypeBuilder<Redirect> b)
    {
        b.ToTable("Redirect", "web", t => t.HasCheckConstraint("CK_Redirect_StatusCode", "[StatusCode] IN (301, 302, 307, 308)"));
        b.Property(x => x.FromPath).HasMaxLength(400);
        b.Property(x => x.ToUrl).HasMaxLength(1000);
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.FromPath }).IsUnique();
    }
}
