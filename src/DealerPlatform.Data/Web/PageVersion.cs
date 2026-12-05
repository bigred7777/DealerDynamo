using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class PageVersion : TenantEntity, ISoftDeletable
{
    public Guid PageId { get; set; }
    public int VersionNumber { get; set; }
    /// <summary>Structured content blocks.</summary>
    public string BlocksJson { get; set; } = "[]";
    public string? SeoTitle { get; set; }
    public string? SeoDescription { get; set; }
    public bool IsDeleted { get; set; }
}

public class PageVersionConfiguration : IEntityTypeConfiguration<PageVersion>
{
    public void Configure(EntityTypeBuilder<PageVersion> b)
    {
        b.ToTable("PageVersion", "web", t => t.HasCheckConstraint("CK_PageVersion_BlocksJson", "ISJSON([BlocksJson]) = 1"));
        b.Property(x => x.BlocksJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.SeoTitle).HasMaxLength(200);
        b.Property(x => x.SeoDescription).HasMaxLength(500);
        b.HasOne<Page>().WithMany().HasForeignKey(x => x.PageId);
        b.HasAlternateKey(x => new { x.TenantId, x.PageId, x.Id }).HasName("AK_PageVersion_Tenant_Page_Id");
        b.HasIndex(x => new { x.PageId, x.VersionNumber }).IsUnique();
    }
}
