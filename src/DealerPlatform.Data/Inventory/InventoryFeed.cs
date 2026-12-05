using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>An outbound syndication destination for a rooftop's inventory.</summary>
public class InventoryFeed : RooftopEntity
{
    public string Name { get; set; } = "";
    public FeedDestination Destination { get; set; }
    public string? MappingConfigJson { get; set; }
    public bool IsEnabled { get; set; } = true;
}

public class InventoryFeedConfiguration : IEntityTypeConfiguration<InventoryFeed>
{
    public void Configure(EntityTypeBuilder<InventoryFeed> b)
    {
        b.ToTable("InventoryFeed", "inventory", t => t.HasCheckConstraint("CK_InventoryFeed_MappingConfigJson", "ISJSON([MappingConfigJson]) = 1"));
        b.Property(x => x.Name).HasMaxLength(100);
        b.Property(x => x.Destination).AsStringEnum();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName("AK_InventoryFeed_Tenant_Rooftop_Id");
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Name }).IsUnique();
    }
}
