using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Service;

public class LoanerAgreement : RooftopEntity
{
    public Guid LoanerVehicleId { get; set; }
    public Guid CustomerId { get; set; }
    public Guid? RepairOrderId { get; set; }
    public DateTime OutAt { get; set; }
    public DateTime? DueAt { get; set; }
    public DateTime? ReturnedAt { get; set; }
    public int? OdometerOut { get; set; }
    public int? OdometerIn { get; set; }
}

public class LoanerAgreementConfiguration : IEntityTypeConfiguration<LoanerAgreement>
{
    public void Configure(EntityTypeBuilder<LoanerAgreement> b)
    {
        b.ToTable("LoanerAgreement", "service");
        foreach (var p in new[] { nameof(LoanerAgreement.OutAt), nameof(LoanerAgreement.DueAt), nameof(LoanerAgreement.ReturnedAt) })
            b.Property(p).HasColumnType("datetime2(3)");
        b.BelongsTo<LoanerAgreement, LoanerVehicle>(nameof(LoanerAgreement.LoanerVehicleId));
        b.BelongsTo<LoanerAgreement, RepairOrder>(nameof(LoanerAgreement.RepairOrderId));
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.LoanerVehicleId });
    }
}
