using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class ServiceAppointment : RooftopEntity
{
    public Guid CustomerId { get; set; }
    public Guid VehicleId { get; set; }
    public Guid? AdvisorId { get; set; }
    public DateTime ScheduledAt { get; set; }
    public string? Concerns { get; set; }
    public TransportType Transport { get; set; }
    public AppointmentStatus Status { get; set; }
}

public class ServiceAppointmentConfiguration : IEntityTypeConfiguration<ServiceAppointment>
{
    public void Configure(EntityTypeBuilder<ServiceAppointment> b)
    {
        b.ToTable("ServiceAppointment", "service");
        b.Property(x => x.ScheduledAt).HasColumnType("datetime2(3)");
        b.Property(x => x.Transport).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.AdvisorId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ScheduledAt });
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
