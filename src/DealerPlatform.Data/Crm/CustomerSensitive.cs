using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>1:1 with Customer. Encrypted columns hold app-level envelope ciphertext (Plan 2 adds the code).</summary>
public class CustomerSensitive : TenantEntity, ISoftDeletable, IAudited
{
    public Guid CustomerId { get; set; }
    public byte[]? SsnEncrypted { get; set; }
    public byte[]? DateOfBirthEncrypted { get; set; }
    public byte[]? DriverLicenseNumberEncrypted { get; set; }
    public string? DriverLicenseState { get; set; }
    public DateOnly? DriverLicenseExpiry { get; set; }
    /// <summary>Last four SSN digits, stored in clear for search.</summary>
    public string? SsnLast4 { get; set; }
    public string EncryptionKeyId { get; set; } = "";
    public bool IsDeleted { get; set; }
}

public class CustomerSensitiveConfiguration : IEntityTypeConfiguration<CustomerSensitive>
{
    public void Configure(EntityTypeBuilder<CustomerSensitive> b)
    {
        b.ToTable("CustomerSensitive", "crm", t =>
            t.HasCheckConstraint("CK_CustomerSensitive_SsnLast4", "[SsnLast4] LIKE '[0-9][0-9][0-9][0-9]'"));
        b.Property(x => x.SsnEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.DateOfBirthEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.DriverLicenseNumberEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.DriverLicenseState).HasColumnType("char(2)");
        b.Property(x => x.SsnLast4).HasColumnType("char(4)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.CustomerId }).IsUnique();
    }
}
