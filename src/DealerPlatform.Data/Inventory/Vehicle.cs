using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>One row per physical vehicle ever known: stock units, trade-ins, customer-owned service vehicles.</summary>
public class Vehicle : TenantEntity
{
    /// <summary>Optional: pre-1981, trailers, powersports, grey-market and not-yet-known VINs are real. Format is checked in the app.</summary>
    public string? Vin { get; set; }
    public int Year { get; set; }
    public string Make { get; set; } = "";
    public string Model { get; set; } = "";
    public string? Trim { get; set; }
    public string? BodyStyle { get; set; }
    public string? Engine { get; set; }
    public string? Transmission { get; set; }
    public string? Drivetrain { get; set; }
    public string? FuelType { get; set; }
    public string? ExteriorColor { get; set; }
    public string? InteriorColor { get; set; }
    public int? Doors { get; set; }
    /// <summary>Original MSRP.</summary>
    public decimal? Msrp { get; set; }
    public string? DecodedJson { get; set; }
}

public class VehicleConfiguration : IEntityTypeConfiguration<Vehicle>
{
    public void Configure(EntityTypeBuilder<Vehicle> b)
    {
        b.ToTable("Vehicle", "inventory", t => t.HasCheckConstraint("CK_Vehicle_DecodedJson", "ISJSON([DecodedJson]) = 1"));
        b.Property(x => x.Vin).HasMaxLength(17);
        b.Property(x => x.Make).HasMaxLength(100);
        b.Property(x => x.Model).HasMaxLength(100);
        b.HasIndex(x => new { x.TenantId, x.Vin }).IsUnique().HasFilter("[Vin] IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.Make, x.Model, x.Year });
    }
}
