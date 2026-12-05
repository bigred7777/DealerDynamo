using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class ROLabor : RooftopEntity
{
    public Guid ROLineId { get; set; }
    public Guid? TechnicianId { get; set; }
    public decimal ActualHours { get; set; }
    /// <summary>Sold (flat-rate) hours.</summary>
    public decimal FlagHours { get; set; }
    public decimal LaborRate { get; set; }
    public decimal Amount { get; set; }
}

public class ROLaborConfiguration : IEntityTypeConfiguration<ROLabor>
{
    public void Configure(EntityTypeBuilder<ROLabor> b)
    {
        b.ToTable("ROLabor", "service", t => t.HasCheckConstraint("CK_ROLabor_Hours", "[ActualHours] >= 0 AND [FlagHours] >= 0"));
        b.Property(x => x.ActualHours).HasPrecision(18, 4);
        b.Property(x => x.FlagHours).HasPrecision(18, 4);
        b.BelongsTo<ROLabor, ROLine>(nameof(ROLabor.ROLineId));
        b.BelongsTo<ROLabor, Technician>(nameof(ROLabor.TechnicianId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ROLineId });
    }
}
