using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Global reference: a jurisdiction's tax rate and rules for vehicle sales over a date range.</summary>
public class TaxRule : Entity, IAudited
{
    public Guid TaxJurisdictionId { get; set; }
    /// <summary>Null applies to every deal type.</summary>
    public DealType? DealType { get; set; }
    public decimal Rate { get; set; }
    public bool TaxesFees { get; set; }
    public bool TradeInReducesBase { get; set; }
    public DateOnly EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
}

public class TaxRuleConfiguration : IEntityTypeConfiguration<TaxRule>
{
    public void Configure(EntityTypeBuilder<TaxRule> b)
    {
        b.ToTable("TaxRule", "sales");
        b.Property(x => x.DealType).AsStringEnum();
        b.Property(x => x.Rate).HasPrecision(9, 6);
        b.HasOne<TaxJurisdiction>().WithMany().HasForeignKey(x => x.TaxJurisdictionId);
        b.HasIndex(x => new { x.TaxJurisdictionId, x.EffectiveFrom });
    }
}
