using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Factory option or package, from VIN decode or manual entry.</summary>
public class VehicleOption : TenantEntity
{
    public Guid VehicleId { get; set; }
    public string? Code { get; set; }
    public string Description { get; set; } = "";
    public decimal? Msrp { get; set; }
}

public class VehicleOptionConfiguration : IEntityTypeConfiguration<VehicleOption>
{
    public void Configure(EntityTypeBuilder<VehicleOption> b)
    {
        b.ToTable("VehicleOption", "inventory");
        b.Property(x => x.Code).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
    }
}
