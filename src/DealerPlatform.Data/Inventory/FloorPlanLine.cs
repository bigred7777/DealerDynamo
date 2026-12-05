using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>A floor plan credit line with a lender.</summary>
public class FloorPlanLine : RooftopEntity
{
    public string LenderName { get; set; } = "";
    public string? AccountNumber { get; set; }
    public decimal? CreditLimit { get; set; }
    public decimal? InterestRate { get; set; }
    /// <summary>JSON: curtailment schedule (days since funding and percent of principal due).</summary>
    public string? CurtailmentScheduleJson { get; set; }
    public bool IsActive { get; set; } = true;
}

public class FloorPlanLineConfiguration : IEntityTypeConfiguration<FloorPlanLine>
{
    public void Configure(EntityTypeBuilder<FloorPlanLine> b)
    {
        b.ToTable("FloorPlanLine", "inventory", t => t.HasCheckConstraint("CK_FloorPlanLine_CurtailmentScheduleJson", "ISJSON([CurtailmentScheduleJson]) = 1"));
        b.Property(x => x.LenderName).HasMaxLength(100);
        b.Property(x => x.AccountNumber).HasMaxLength(40);
        b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName("AK_FloorPlanLine_Tenant_Rooftop_Id");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
    }
}
