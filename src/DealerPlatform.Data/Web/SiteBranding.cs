using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class SiteBranding : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string? LogoUrl { get; set; }
    public string? PrimaryColor { get; set; }
    public string? SecondaryColor { get; set; }
    public string? FontFamily { get; set; }
    /// <summary>OEM brand-compliance settings.</summary>
    public string? OemComplianceJson { get; set; }
    public bool IsDeleted { get; set; }
}

public class SiteBrandingConfiguration : IEntityTypeConfiguration<SiteBranding>
{
    public void Configure(EntityTypeBuilder<SiteBranding> b)
    {
        b.ToTable("SiteBranding", "web", t => t.HasCheckConstraint("CK_SiteBranding_OemComplianceJson", "ISJSON([OemComplianceJson]) = 1"));
        b.Property(x => x.LogoUrl).HasMaxLength(500);
        b.Property(x => x.PrimaryColor).HasMaxLength(16);
        b.Property(x => x.SecondaryColor).HasMaxLength(16);
        b.Property(x => x.OemComplianceJson).HasColumnType("nvarchar(max)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasIndex(x => new { x.TenantId, x.SiteId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
