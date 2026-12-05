using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

public class DealTax : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid TaxJurisdictionId { get; set; }
    public decimal Rate { get; set; }
    public decimal TaxableBase { get; set; }
    public decimal Amount { get; set; }
}

public class DealTaxConfiguration : IEntityTypeConfiguration<DealTax>
{
    public void Configure(EntityTypeBuilder<DealTax> b)
    {
        b.ToTable("DealTax", "sales");
        b.Property(x => x.Rate).HasPrecision(9, 6);
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<TaxJurisdiction>().WithMany().HasForeignKey(x => x.TaxJurisdictionId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId, x.TaxJurisdictionId }).IsUnique();
    }
}
