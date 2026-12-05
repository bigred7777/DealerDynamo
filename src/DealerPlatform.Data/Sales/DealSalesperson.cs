using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Join row between a deal and a salesperson. Each split is 0..1; Plan 5 validates that a deal's splits sum to 1.</summary>
public class DealSalesperson : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid UserId { get; set; }
    public decimal SplitPercent { get; set; }
}

public class DealSalespersonConfiguration : IEntityTypeConfiguration<DealSalesperson>
{
    public void Configure(EntityTypeBuilder<DealSalesperson> b)
    {
        b.ToTable("DealSalesperson", "sales", t =>
            t.HasCheckConstraint("CK_DealSalesperson_SplitPercent", "[SplitPercent] >= 0 AND [SplitPercent] <= 1"));
        b.Property(x => x.SplitPercent).HasPrecision(9, 6);
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId, x.UserId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.UserId });
    }
}
