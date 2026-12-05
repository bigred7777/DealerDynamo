using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class LoanerVehicle : RooftopEntity
{
    public Guid VehicleId { get; set; }
    public string FleetNumber { get; set; } = "";
    public LoanerStatus Status { get; set; }
}

public class LoanerVehicleConfiguration : IEntityTypeConfiguration<LoanerVehicle>
{
    public void Configure(EntityTypeBuilder<LoanerVehicle> b)
    {
        b.ToTable("LoanerVehicle", "service");
        b.Property(x => x.FleetNumber).HasMaxLength(40);
        b.Property(x => x.Status).AsStringEnum();
        b.AllowsRooftopChildren();
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.FleetNumber }).IsUnique();
    }
}
