using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>Global OEM price file row (list, cost, supersession); the app only reads it.</summary>
public class PartCatalog : Entity
{
    public Guid ManufacturerId { get; set; }
    public string PartNumber { get; set; } = "";
    public string Description { get; set; } = "";
    public decimal ListPrice { get; set; }
    public decimal Cost { get; set; }
    public string? SupersededByPartNumber { get; set; }
}

public class PartCatalogConfiguration : IEntityTypeConfiguration<PartCatalog>
{
    public void Configure(EntityTypeBuilder<PartCatalog> b)
    {
        b.ToTable("PartCatalog", "parts");
        b.Property(x => x.PartNumber).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.Property(x => x.SupersededByPartNumber).HasMaxLength(40);
        b.HasOne<Manufacturer>().WithMany().HasForeignKey(x => x.ManufacturerId);
        b.HasIndex(x => new { x.ManufacturerId, x.PartNumber }).IsUnique();
    }
}
