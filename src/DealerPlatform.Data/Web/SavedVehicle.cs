using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

public class SavedVehicle : TenantEntity, ISoftDeletable
{
    public Guid ShopperSessionId { get; set; }
    public Guid VehicleId { get; set; }
    public DateTime SavedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class SavedVehicleConfiguration : IEntityTypeConfiguration<SavedVehicle>
{
    public void Configure(EntityTypeBuilder<SavedVehicle> b)
    {
        b.ToTable("SavedVehicle", "web");
        b.Property(x => x.SavedAt).HasColumnType("datetime2(3)");
        b.HasOne<ShopperSession>().WithMany().HasForeignKey(x => x.ShopperSessionId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasIndex(x => new { x.TenantId, x.ShopperSessionId, x.VehicleId }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
