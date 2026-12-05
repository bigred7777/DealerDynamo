using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Global reference: a state, county, city or district that taxes vehicle sales.</summary>
public class TaxJurisdiction : Entity, IAudited
{
    public string Name { get; set; } = "";
    public TaxJurisdictionLevel Level { get; set; }
    public string Code { get; set; } = "";
}

public class TaxJurisdictionConfiguration : IEntityTypeConfiguration<TaxJurisdiction>
{
    public void Configure(EntityTypeBuilder<TaxJurisdiction> b)
    {
        b.ToTable("TaxJurisdiction", "sales");
        b.Property(x => x.Level).AsStringEnum();
        b.Property(x => x.Code).HasMaxLength(40);
        b.HasIndex(x => new { x.Level, x.Code }).IsUnique();
    }
}
