using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

public class Part : RooftopEntity
{
    public Guid ManufacturerId { get; set; }
    public string PartNumber { get; set; } = "";
    public string Description { get; set; } = "";
    public string? BinLocation { get; set; }
    public string? Source { get; set; }
    public string? Class { get; set; }
    public decimal Cost { get; set; }
    public decimal List { get; set; }
    public StockingStatus StockingStatus { get; set; }
}

public class PartConfiguration : IEntityTypeConfiguration<Part>
{
    public void Configure(EntityTypeBuilder<Part> b)
    {
        b.ToTable("Part", "parts");
        b.Property(x => x.PartNumber).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.BinLocation).HasMaxLength(40);
        b.Property(x => x.Source).HasMaxLength(40);
        b.Property(x => x.Class).HasMaxLength(40);
        b.Property(x => x.StockingStatus).AsStringEnum();
        b.AllowsRooftopChildren();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Manufacturer>().WithMany().HasForeignKey(x => x.ManufacturerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ManufacturerId, x.PartNumber }).IsUnique();
    }
}
