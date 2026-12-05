using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>The customer's "garage". VehicleId has no FK yet: Task 6 adds it to inventory.Vehicle.</summary>
public class CustomerVehicle : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public Guid VehicleId { get; set; }
    public VehicleRelationship Relationship { get; set; }
    public DateOnly? FromDate { get; set; }
    public DateOnly? ToDate { get; set; }
    public bool IsDeleted { get; set; }
}

public class CustomerVehicleConfiguration : IEntityTypeConfiguration<CustomerVehicle>
{
    public void Configure(EntityTypeBuilder<CustomerVehicle> b)
    {
        b.ToTable("CustomerVehicle", "crm", t =>
            t.HasCheckConstraint("CK_CustomerVehicle_Dates", "[ToDate] IS NULL OR [FromDate] IS NULL OR [ToDate] >= [FromDate]"));
        b.Property(x => x.Relationship).AsStringEnum();
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
