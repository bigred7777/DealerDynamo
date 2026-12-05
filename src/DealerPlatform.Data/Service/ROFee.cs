using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Shop supplies, hazmat, disposal.</summary>
public class ROFee : RooftopEntity
{
    public Guid RepairOrderId { get; set; }
    public string FeeType { get; set; } = "";
    public string? Description { get; set; }
    public decimal Amount { get; set; }
}

public class ROFeeConfiguration : IEntityTypeConfiguration<ROFee>
{
    public void Configure(EntityTypeBuilder<ROFee> b)
    {
        b.ToTable("ROFee", "service");
        b.Property(x => x.FeeType).HasMaxLength(40);
        b.Property(x => x.Description).HasMaxLength(500);
        b.BelongsTo<ROFee, RepairOrder>(nameof(ROFee.RepairOrderId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.RepairOrderId });
    }
}
