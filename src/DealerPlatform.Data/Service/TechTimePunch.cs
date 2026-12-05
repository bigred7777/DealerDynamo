using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>A technician clocked on to an RO (or one line of it); feeds efficiency and productivity reports.</summary>
public class TechTimePunch : RooftopEntity
{
    public Guid TechnicianId { get; set; }
    public Guid RepairOrderId { get; set; }
    public Guid? ROLineId { get; set; }
    public DateTime ClockOnAt { get; set; }
    public DateTime? ClockOffAt { get; set; }
}

public class TechTimePunchConfiguration : IEntityTypeConfiguration<TechTimePunch>
{
    public void Configure(EntityTypeBuilder<TechTimePunch> b)
    {
        b.ToTable("TechTimePunch", "service", t =>
            t.HasCheckConstraint("CK_TechTimePunch_ClockOff", "[ClockOffAt] IS NULL OR [ClockOffAt] > [ClockOnAt]"));
        b.Property(x => x.ClockOnAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ClockOffAt).HasColumnType("datetime2(3)");
        b.BelongsTo<TechTimePunch, Technician>(nameof(TechTimePunch.TechnicianId));
        b.BelongsTo<TechTimePunch, RepairOrder>(nameof(TechTimePunch.RepairOrderId));
        b.BelongsTo<TechTimePunch, ROLine>(nameof(TechTimePunch.ROLineId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.TechnicianId, x.ClockOnAt });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.RepairOrderId });
    }
}
