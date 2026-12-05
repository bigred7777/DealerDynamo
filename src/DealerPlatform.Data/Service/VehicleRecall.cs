using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>An open or remedied recall on a vehicle the tenant knows about.</summary>
public class VehicleRecall : TenantEntity
{
    public Guid VehicleId { get; set; }
    public Guid RecallId { get; set; }
    public VehicleRecallStatus Status { get; set; }
    public DateTime? RemedyAt { get; set; }
}

public class VehicleRecallConfiguration : IEntityTypeConfiguration<VehicleRecall>
{
    public void Configure(EntityTypeBuilder<VehicleRecall> b)
    {
        b.ToTable("VehicleRecall", "service");
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.RemedyAt).HasColumnType("datetime2(3)");
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<Recall>().WithMany().HasForeignKey(x => x.RecallId);
        b.HasIndex(x => new { x.TenantId, x.VehicleId, x.RecallId }).IsUnique();
        b.HasIndex(x => x.RecallId);
    }
}
