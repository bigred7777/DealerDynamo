using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Commission calculated for one person on one deal.</summary>
public class DealCommission : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid UserId { get; set; }
    public CommissionRole Role { get; set; }
    public decimal Amount { get; set; }
    public DateTime CalculatedAt { get; set; }
}

public class DealCommissionConfiguration : IEntityTypeConfiguration<DealCommission>
{
    public void Configure(EntityTypeBuilder<DealCommission> b)
    {
        b.ToTable("DealCommission", "sales");
        b.Property(x => x.Role).AsStringEnum();
        b.Property(x => x.CalculatedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId, x.UserId, x.Role }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.UserId });
    }
}
