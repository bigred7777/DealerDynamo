using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Hourly labor rate by pay type and department, from an effective date.</summary>
public class LaborRate : RooftopEntity
{
    public Guid PayTypeId { get; set; }
    public string Department { get; set; } = "";
    public decimal Rate { get; set; }
    public DateOnly EffectiveFrom { get; set; }
}

public class LaborRateConfiguration : IEntityTypeConfiguration<LaborRate>
{
    public void Configure(EntityTypeBuilder<LaborRate> b)
    {
        b.ToTable("LaborRate", "service", t => t.HasCheckConstraint("CK_LaborRate_Rate", "[Rate] >= 0"));
        b.Property(x => x.Department).HasMaxLength(100);
        b.BelongsTo<LaborRate, PayType>(nameof(LaborRate.PayTypeId));
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.PayTypeId, x.Department, x.EffectiveFrom }).IsUnique();
    }
}
