using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using DealerPlatform.Data.Platform;

namespace DealerPlatform.Data.Inventory;

/// <summary>A vehicle held (or formerly held) in one rooftop's inventory.</summary>
public class StockUnit : RooftopEntity
{
    public Guid VehicleId { get; set; }
    public string StockNumber { get; set; } = "";
    public VehicleCondition Condition { get; set; }
    public StockStatus Status { get; set; }
    public DateTime AcquiredAt { get; set; }
    /// <summary>When the unit left active stock; stops the DaysInStock clock.</summary>
    public DateTime? ClosedAt { get; set; }
    public AcquisitionType AcquisitionType { get; set; }
    public int? Odometer { get; set; }
    public string? LotLocation { get; set; }
    public string? KeyTag { get; set; }

    /// <summary>Database-computed (persisted): false once the unit is Sold, Delivered, Wholesaled, Transferred or Voided. Never written.</summary>
    public bool IsActiveStock { get; private set; }

    /// <summary>Database-computed: days from AcquiredAt to ClosedAt (or now).</summary>
    public int DaysInStock { get; private set; }
}

public class StockUnitConfiguration : IEntityTypeConfiguration<StockUnit>
{
    public void Configure(EntityTypeBuilder<StockUnit> b)
    {
        b.ToTable("StockUnit", "inventory");
        b.Property(x => x.StockNumber).HasMaxLength(40);
        b.Property(x => x.Condition).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.AcquisitionType).AsStringEnum();
        b.Property(x => x.AcquiredAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ClosedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.LotLocation).HasMaxLength(100);
        b.Property(x => x.KeyTag).HasMaxLength(40);

        b.Property(x => x.IsActiveStock).HasComputedColumnSql(
            "CAST(CASE WHEN [Status] IN ('Sold','Delivered','Wholesaled','Transferred','Voided') THEN 0 ELSE 1 END AS BIT)",
            stored: true);
        b.Property(x => x.DaysInStock).HasComputedColumnSql(
            "DATEDIFF(DAY, [AcquiredAt], COALESCE([ClosedAt], SYSUTCDATETIME()))");

        // Children and deals reference stock at their own rooftop only.
        b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName("AK_StockUnit_Tenant_Rooftop_Id");
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StockNumber }).IsUnique();
        // A vehicle is in active stock at most once per tenant. SQL Server cannot filter an index on a computed column
        // (even a persisted one) and does not allow NOT IN, so the filter spells out IsActiveStock's status list as
        // AND-ed <>. Keep it in step with the computed column above; a test checks every status.
        b.HasIndex(x => new { x.TenantId, x.VehicleId }).IsUnique()
            .HasFilter("[Status] <> 'Sold' AND [Status] <> 'Delivered' AND [Status] <> 'Wholesaled' AND [Status] <> 'Transferred' AND [Status] <> 'Voided'")
            .HasDatabaseName("UX_StockUnit_ActiveVehicle");
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });

        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
    }
}
