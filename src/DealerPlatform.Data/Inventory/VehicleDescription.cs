using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Marketing comments and highlighted features for a stock unit (at most one per unit).</summary>
public class VehicleDescription : RooftopEntity
{
    public Guid StockUnitId { get; set; }
    public string? Comments { get; set; }
    /// <summary>JSON array of highlighted features.</summary>
    public string? HighlightsJson { get; set; }
}

public class VehicleDescriptionConfiguration : IEntityTypeConfiguration<VehicleDescription>
{
    public void Configure(EntityTypeBuilder<VehicleDescription> b)
    {
        b.ToTable("VehicleDescription", "inventory", t => t.HasCheckConstraint("CK_VehicleDescription_HighlightsJson", "ISJSON([HighlightsJson]) = 1"));
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.StockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockUnitId }).IsUnique();
    }
}
