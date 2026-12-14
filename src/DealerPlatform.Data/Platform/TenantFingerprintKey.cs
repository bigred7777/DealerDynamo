using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A dealership's fingerprint key: the HMAC-SHA256 key for <c>platform.User.EmailFingerprint</c>, stored only wrapped by the same
/// key-encryption key (KEK) as <see cref="TenantDataKey"/>. Exactly one per dealership (a unique index, so two concurrent first uses cannot
/// create two keys and silently end uniqueness); fingerprints do not rotate with data keys. Insert-only for the app login (manifest
/// <c>ReadInsert</c>), under row-level security; deliberately not IAudited (no key material in audit JSON).
/// </summary>
public class TenantFingerprintKey : TenantEntity
{
    /// <summary>Unique per dealership (there is only one key per dealership).</summary>
    public string KeyId { get; set; } = "";
    public byte[] WrappedKey { get; set; } = [];
    public string KekId { get; set; } = "";
    public DateTime ActivatedAt { get; set; }
}

public class TenantFingerprintKeyConfiguration : IEntityTypeConfiguration<TenantFingerprintKey>
{
    public void Configure(EntityTypeBuilder<TenantFingerprintKey> b)
    {
        b.ToTable("TenantFingerprintKey", "platform");
        b.Property(x => x.KeyId).HasMaxLength(100);
        b.Property(x => x.WrappedKey).HasColumnType("varbinary(512)");
        b.Property(x => x.KekId).HasMaxLength(200);
        b.Property(x => x.ActivatedAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => x.TenantId).IsUnique().HasDatabaseName("UX_TenantFingerprintKey_Tenant");
    }
}
