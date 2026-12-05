using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Materialized gross for reporting; one row per deal.</summary>
public class DealGross : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public decimal FrontGross { get; set; }
    public decimal BackGross { get; set; }
    /// <summary>Database-computed (persisted): FrontGross + BackGross. Never written.</summary>
    public decimal TotalGross { get; private set; }
    public DateTime CalculatedAt { get; set; }
}

public class DealGrossConfiguration : IEntityTypeConfiguration<DealGross>
{
    public void Configure(EntityTypeBuilder<DealGross> b)
    {
        b.ToTable("DealGross", "sales");
        b.Property(x => x.TotalGross).HasColumnType("decimal(19,4)").HasComputedColumnSql("[FrontGross] + [BackGross]", stored: true);
        b.Property(x => x.CalculatedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasIndex(x => new { x.TenantId, x.DealId }).IsUnique();
    }
}
