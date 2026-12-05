using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>A cycle or annual count session.</summary>
public class PhysicalInventory : RooftopEntity
{
    public string Name { get; set; } = "";
    public PhysicalInventoryKind Kind { get; set; }
    public PhysicalInventoryStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
}

public class PhysicalInventoryConfiguration : IEntityTypeConfiguration<PhysicalInventory>
{
    public void Configure(EntityTypeBuilder<PhysicalInventory> b)
    {
        b.ToTable("PhysicalInventory", "parts");
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.StartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ClosedAt).HasColumnType("datetime2(3)");
        b.AllowsRooftopChildren();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
    }
}
