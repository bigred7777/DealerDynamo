using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class NavigationMenu : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Name { get; set; } = "";
    public MenuLocation Location { get; set; }
    public bool IsDeleted { get; set; }
}

public class NavigationMenuConfiguration : IEntityTypeConfiguration<NavigationMenu>
{
    public void Configure(EntityTypeBuilder<NavigationMenu> b)
    {
        b.ToTable("NavigationMenu", "web");
        b.Property(x => x.Location).AsStringEnum();
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        b.HasIndex(x => new { x.TenantId, x.SiteId, x.Name }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
