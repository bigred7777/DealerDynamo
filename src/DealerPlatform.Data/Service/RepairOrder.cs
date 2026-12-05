using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class RepairOrder : RooftopEntity
{
    public string RONumber { get; set; } = "";
    public Guid CustomerId { get; set; }
    public Guid VehicleId { get; set; }
    public Guid? AdvisorId { get; set; }
    public DateTime OpenedAt { get; set; }
    public DateTime? PromisedAt { get; set; }
    public DateTime? ClosedAt { get; set; }
    public int? OdometerIn { get; set; }
    public int? OdometerOut { get; set; }
    public RoStatus Status { get; set; }
    public string? TagNumber { get; set; }
}

public class RepairOrderConfiguration : IEntityTypeConfiguration<RepairOrder>
{
    public void Configure(EntityTypeBuilder<RepairOrder> b)
    {
        b.ToTable("RepairOrder", "service");
        b.Property(x => x.RONumber).HasMaxLength(40);
        b.Property(x => x.TagNumber).HasMaxLength(40);
        b.Property(x => x.Status).AsStringEnum();
        foreach (var p in new[] { nameof(RepairOrder.OpenedAt), nameof(RepairOrder.PromisedAt), nameof(RepairOrder.ClosedAt) })
            b.Property(p).HasColumnType("datetime2(3)");
        b.AllowsRooftopChildren();
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.AdvisorId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.RONumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
