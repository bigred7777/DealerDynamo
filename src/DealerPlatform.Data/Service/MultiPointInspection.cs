using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class MultiPointInspection : RooftopEntity
{
    public Guid RepairOrderId { get; set; }
    public Guid? TechnicianId { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Notes { get; set; }
}

public class MultiPointInspectionConfiguration : IEntityTypeConfiguration<MultiPointInspection>
{
    public void Configure(EntityTypeBuilder<MultiPointInspection> b)
    {
        b.ToTable("MultiPointInspection", "service");
        b.Property(x => x.CompletedAt).HasColumnType("datetime2(3)");
        b.AllowsRooftopChildren();
        b.BelongsTo<MultiPointInspection, RepairOrder>(nameof(MultiPointInspection.RepairOrderId));
        b.BelongsTo<MultiPointInspection, Technician>(nameof(MultiPointInspection.TechnicianId));
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.RepairOrderId });
    }
}
