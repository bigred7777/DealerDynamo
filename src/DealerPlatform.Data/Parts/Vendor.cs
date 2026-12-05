using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>Tenant-wide supplier. Parts purchasing uses it now; accounting AP shares it later.</summary>
public class Vendor : TenantEntity
{
    public string VendorNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public string? ContactName { get; set; }
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public string? PaymentTerms { get; set; }
    public bool IsActive { get; set; } = true;
}

public class VendorConfiguration : IEntityTypeConfiguration<Vendor>
{
    public void Configure(EntityTypeBuilder<Vendor> b)
    {
        b.ToTable("Vendor", "parts");
        b.Property(x => x.VendorNumber).HasMaxLength(40);
        b.Property(x => x.ContactName).HasMaxLength(100);
        b.Property(x => x.Email).HasMaxLength(320);
        b.Property(x => x.Phone).HasMaxLength(32);
        b.Property(x => x.PaymentTerms).HasMaxLength(40);
        b.HasIndex(x => new { x.TenantId, x.VendorNumber }).IsUnique();
    }
}
