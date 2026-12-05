using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>A pulled credit report. The stored report is envelope-encrypted; the permissible purpose is mandatory.</summary>
public class CreditReport : RooftopEntity, IAudited
{
    public Guid? DealId { get; set; }
    public Guid CustomerId { get; set; }
    public string Bureau { get; set; } = "";
    public int? Score { get; set; }
    public DateTime PulledAt { get; set; }
    public string PermissiblePurpose { get; set; } = "";
    public byte[]? ReportEncrypted { get; set; }
    public string EncryptionKeyId { get; set; } = "";
    public ComplianceResult? RedFlagsResult { get; set; }
}

public class CreditReportConfiguration : IEntityTypeConfiguration<CreditReport>
{
    public void Configure(EntityTypeBuilder<CreditReport> b)
    {
        b.ToTable("CreditReport", "fi");
        b.Property(x => x.Bureau).HasMaxLength(40);
        b.Property(x => x.PulledAt).HasColumnType("datetime2(3)");
        b.Property(x => x.PermissiblePurpose).HasMaxLength(100).IsRequired();
        b.Property(x => x.ReportEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.Property(x => x.RedFlagsResult).AsStringEnum();
        b.BelongsToDeal(x => x.DealId);
        // DealId is optional, so the rooftop needs its own composite (TenantId, RooftopId) FK.
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
    }
}
