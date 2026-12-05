using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>A trade-in. NewStockUnitId is set when the trade becomes stock on booking.</summary>
public class DealTrade : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid VehicleId { get; set; }
    public Guid? AppraisalId { get; set; }
    public decimal Allowance { get; set; }
    public decimal Acv { get; set; }
    public decimal Payoff { get; set; }
    public string? PayoffLender { get; set; }
    public string? LienHolder { get; set; }
    public Guid? NewStockUnitId { get; set; }
}

public class DealTradeConfiguration : IEntityTypeConfiguration<DealTrade>
{
    public void Configure(EntityTypeBuilder<DealTrade> b)
    {
        b.ToTable("DealTrade", "sales");
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<Appraisal>().WithMany().HasForeignKey(x => x.AppraisalId);
        b.HasOne<StockUnit>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.NewStockUnitId })
            .HasPrincipalKey(u => new { u.TenantId, u.RooftopId, u.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
