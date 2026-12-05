using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>A vehicle of interest: a stock vehicle (VehicleId) or a desired spec.</summary>
public class OpportunityVehicle : TenantEntity, ISoftDeletable
{
    public Guid OpportunityId { get; set; }
    public Guid? VehicleId { get; set; }
    public int? DesiredYear { get; set; }
    public string? DesiredMake { get; set; }
    public string? DesiredModel { get; set; }
    public string? DesiredTrim { get; set; }
    public bool IsDeleted { get; set; }
}

public class OpportunityVehicleConfiguration : IEntityTypeConfiguration<OpportunityVehicle>
{
    public void Configure(EntityTypeBuilder<OpportunityVehicle> b)
    {
        b.ToTable("OpportunityVehicle", "crm");
        b.HasOne<Opportunity>().WithMany().HasForeignKey(x => x.OpportunityId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
    }
}
