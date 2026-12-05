using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>
/// A deal at one rooftop. System-versioned (history in sales.DealHistory). Milestones are independent dates:
/// a spot delivery sets DeliveredAt before FundedAt. The link to the opportunity lives on crm.Opportunity.DealId.
/// </summary>
public class Deal : RooftopEntity, IAudited
{
    public string DealNumber { get; set; } = "";
    public DealType Type { get; set; }
    public DealStatus Status { get; set; }
    public Guid? SalesManagerId { get; set; }
    public Guid? FiManagerId { get; set; }
    public DateTime? LockedAt { get; set; }
    public DateTime? ContractedAt { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? FundedAt { get; set; }
    public DateTime? BookedAt { get; set; }
    public DateTime? UnwoundAt { get; set; }
}

public class DealConfiguration : IEntityTypeConfiguration<Deal>
{
    public void Configure(EntityTypeBuilder<Deal> b)
    {
        b.ToTable("Deal", "sales", t => t.IsTemporal(h =>
        {
            h.UseHistoryTable("DealHistory", "sales");
            h.HasPeriodStart("PeriodStart");
            h.HasPeriodEnd("PeriodEnd");
        }));
        b.Property(x => x.DealNumber).HasMaxLength(40);
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        foreach (var p in new[] { nameof(Deal.LockedAt), nameof(Deal.ContractedAt), nameof(Deal.DeliveredAt), nameof(Deal.FundedAt), nameof(Deal.BookedAt), nameof(Deal.UnwoundAt) })
            b.Property(p).HasColumnType("datetime2(3)");

        // Children reference the deal through this key so they stay at the deal's rooftop.
        b.HasAlternateKey(x => new { x.TenantId, x.RooftopId, x.Id }).HasName("AK_Deal_Tenant_Rooftop_Id");
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });

        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.SalesManagerId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.FiManagerId);
    }
}
