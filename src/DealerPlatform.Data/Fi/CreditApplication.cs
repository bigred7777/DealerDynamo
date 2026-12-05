using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>Credit application. Income, employer and residence are envelope-encrypted (Plan 2 adds the code).</summary>
public class CreditApplication : RooftopEntity, IAudited
{
    /// <summary>Null for online applications and pre-qualification before a deal exists.</summary>
    public Guid? DealId { get; set; }
    public Guid CustomerId { get; set; }
    public byte[]? IncomeEncrypted { get; set; }
    public byte[]? EmployerEncrypted { get; set; }
    public byte[]? ResidenceEncrypted { get; set; }
    public string EncryptionKeyId { get; set; } = "";
    /// <summary>When the applicant consented to the credit pull. Required.</summary>
    public DateTime ConsentAt { get; set; }
}

public class CreditApplicationConfiguration : IEntityTypeConfiguration<CreditApplication>
{
    public void Configure(EntityTypeBuilder<CreditApplication> b)
    {
        b.ToTable("CreditApplication", "fi");
        b.Property(x => x.IncomeEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.EmployerEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.ResidenceEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.Property(x => x.ConsentAt).HasColumnType("datetime2(3)").IsRequired();
        b.BelongsToDeal(x => x.DealId);
        // DealId is optional, so the rooftop needs its own composite (TenantId, RooftopId) FK.
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
    }
}
