using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>SEO defaults per page/content type (title templates, schema.org options, sitemap config).</summary>
public class SeoSetting : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    /// <summary>Page or content type this applies to, e.g. VehicleDetail.</summary>
    public string Scope { get; set; } = "";
    public string? TitleTemplate { get; set; }
    public string? DescriptionTemplate { get; set; }
    public string? SchemaOrgJson { get; set; }
    public string? SitemapConfigJson { get; set; }
    public bool IsDeleted { get; set; }
}

public class SeoSettingConfiguration : IEntityTypeConfiguration<SeoSetting>
{
    public void Configure(EntityTypeBuilder<SeoSetting> b)
    {
        b.ToTable("SeoSetting", "web", t =>
        {
            t.HasCheckConstraint("CK_SeoSetting_SchemaOrgJson", "ISJSON([SchemaOrgJson]) = 1");
            t.HasCheckConstraint("CK_SeoSetting_SitemapConfigJson", "ISJSON([SitemapConfigJson]) = 1");
        });
        b.Property(x => x.Scope).HasMaxLength(40);
        b.Property(x => x.TitleTemplate).HasMaxLength(200);
        b.Property(x => x.DescriptionTemplate).HasMaxLength(500);
        b.Property(x => x.SchemaOrgJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.SitemapConfigJson).HasColumnType("nvarchar(max)");
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.Scope }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
