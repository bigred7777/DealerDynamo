using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class MenuItem : TenantEntity, ISoftDeletable
{
    public Guid MenuId { get; set; }
    public Guid? ParentItemId { get; set; }
    public string Label { get; set; } = "";
    /// <summary>Internal page, or null when <see cref="Url"/> is an external link.</summary>
    public Guid? PageId { get; set; }
    public string? Url { get; set; }
    public int SortOrder { get; set; }
    public bool IsDeleted { get; set; }
}

public class MenuItemConfiguration : IEntityTypeConfiguration<MenuItem>
{
    public void Configure(EntityTypeBuilder<MenuItem> b)
    {
        b.ToTable("MenuItem", "web");
        b.Property(x => x.Url).HasMaxLength(500);
        b.HasOne<NavigationMenu>().WithMany().HasForeignKey(x => x.MenuId);
        b.HasOne<MenuItem>().WithMany().HasForeignKey(x => x.ParentItemId);
        b.HasOne<Page>().WithMany().HasForeignKey(x => x.PageId);
    }
}
