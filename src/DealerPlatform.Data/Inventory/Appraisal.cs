using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Inventory;

/// <summary>Trade or acquisition appraisal of a vehicle.</summary>
public class Appraisal : TenantEntity
{
    public Guid VehicleId { get; set; }
    public Guid? AppraiserUserId { get; set; }
    public int? Odometer { get; set; }
    public string? ConditionReportJson { get; set; }
    /// <summary>Actual cash value.</summary>
    public decimal? Acv { get; set; }
    public decimal? ReconEstimate { get; set; }
    public string? MarketDataJson { get; set; }
    public decimal? Offer { get; set; }
    public DateTime? ExpiresAt { get; set; }
}

public class AppraisalConfiguration : IEntityTypeConfiguration<Appraisal>
{
    public void Configure(EntityTypeBuilder<Appraisal> b)
    {
        b.ToTable("Appraisal", "inventory", t =>
        {
            t.HasCheckConstraint("CK_Appraisal_ConditionReportJson", "ISJSON([ConditionReportJson]) = 1");
            t.HasCheckConstraint("CK_Appraisal_MarketDataJson", "ISJSON([MarketDataJson]) = 1");
        });
        b.Property(x => x.ExpiresAt).HasColumnType("datetime2(3)");
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.AppraiserUserId);
        b.HasIndex(x => new { x.TenantId, x.VehicleId });
    }
}
