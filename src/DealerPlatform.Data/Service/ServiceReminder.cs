using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

/// <summary>Due-based reminder (mileage or time); can feed a marketing campaign.</summary>
public class ServiceReminder : RooftopEntity
{
    public Guid CustomerId { get; set; }
    public Guid VehicleId { get; set; }
    public string ReminderType { get; set; } = "";
    public DateOnly? DueDate { get; set; }
    public int? DueMileage { get; set; }
    public ReminderStatus Status { get; set; }
    public Guid? CampaignId { get; set; }
}

public class ServiceReminderConfiguration : IEntityTypeConfiguration<ServiceReminder>
{
    public void Configure(EntityTypeBuilder<ServiceReminder> b)
    {
        b.ToTable("ServiceReminder", "service");
        b.Property(x => x.ReminderType).HasMaxLength(40);
        b.Property(x => x.Status).AsStringEnum();
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<Campaign>().WithMany().HasForeignKey(x => x.CampaignId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status, x.DueDate });
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
