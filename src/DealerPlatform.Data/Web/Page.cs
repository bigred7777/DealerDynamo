using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class Page : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    public PageKind Kind { get; set; }
    /// <summary>The live version; always a version of this page (3-column FK). Null until first published.</summary>
    public Guid? PublishedVersionId { get; set; }
    public bool IsDeleted { get; set; }
}

public class PageConfiguration : IEntityTypeConfiguration<Page>
{
    public void Configure(EntityTypeBuilder<Page> b)
    {
        b.ToTable("Page", "web");
        b.Property(x => x.Slug).HasMaxLength(200);
        b.Property(x => x.Title).HasMaxLength(200);
        b.Property(x => x.Kind).AsStringEnum();
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        // Single-column FK (made composite with TenantId by the conventions). That the version belongs to this very page is enforced by a second,
        // hand-written constraint FK_Page_PublishedVersion_SamePage (TenantId, Id, PublishedVersionId) -> PageVersion (TenantId, PageId, Id) in the
        // migration: EF cannot model an FK that reuses the dependent's own key column without nulling Id on fixup.
        b.HasOne<PageVersion>().WithMany().HasForeignKey(x => x.PublishedVersionId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.Slug }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
