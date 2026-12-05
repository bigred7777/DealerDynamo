using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>Default fee by state and deal type; RooftopId null means the whole tenant.</summary>
public class FeeSchedule : TenantEntity, IAudited
{
    public Guid? RooftopId { get; set; }
    public string StateCode { get; set; } = "";
    public DealType? DealType { get; set; }
    public string FeeType { get; set; } = "";
    public decimal Amount { get; set; }
    public bool IsTaxable { get; set; }
}

public class FeeScheduleConfiguration : IEntityTypeConfiguration<FeeSchedule>
{
    public void Configure(EntityTypeBuilder<FeeSchedule> b)
    {
        b.ToTable("FeeSchedule", "sales");
        b.Property(x => x.StateCode).HasColumnType("char(2)");
        b.Property(x => x.DealType).AsStringEnum();
        b.Property(x => x.FeeType).HasMaxLength(40);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.StateCode });
    }
}
