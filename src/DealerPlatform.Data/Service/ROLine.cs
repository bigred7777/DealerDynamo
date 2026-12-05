using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>One job on a repair order, with the three Cs (complaint, cause, correction).</summary>
public class ROLine : RooftopEntity
{
    public Guid RepairOrderId { get; set; }
    public int LineNumber { get; set; }
    public string? Complaint { get; set; }
    public string? Cause { get; set; }
    public string? Correction { get; set; }
    public Guid? OpCodeId { get; set; }
    public Guid PayTypeId { get; set; }
    public Guid? TechnicianId { get; set; }
    public ROLineStatus Status { get; set; }
}

public class ROLineConfiguration : IEntityTypeConfiguration<ROLine>
{
    public void Configure(EntityTypeBuilder<ROLine> b)
    {
        b.ToTable("ROLine", "service");
        b.Property(x => x.Status).AsStringEnum();
        b.AllowsRooftopChildren();
        b.BelongsTo<ROLine, RepairOrder>(nameof(ROLine.RepairOrderId));
        b.BelongsTo<ROLine, OpCode>(nameof(ROLine.OpCodeId));
        b.BelongsTo<ROLine, PayType>(nameof(ROLine.PayTypeId));
        b.BelongsTo<ROLine, Technician>(nameof(ROLine.TechnicianId));
        b.HasIndex(x => new { x.TenantId, x.RepairOrderId, x.LineNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.TechnicianId });
    }
}
