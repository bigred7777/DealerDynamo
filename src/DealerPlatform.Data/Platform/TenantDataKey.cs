using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A tenant's data-encryption key (DEK), stored only wrapped by a key-encryption key (KEK). At most one row per tenant is
/// active (<see cref="RetiredAt"/> is null); retired keys stay so older ciphertext still decrypts. Written by the
/// envelope-encryption service, retired through platform.usp_RetireDataKey; deliberately not IAudited (no key material in audit JSON).
/// </summary>
public class TenantDataKey : TenantEntity
{
    /// <summary>Format <c>dek-{yyyyMMddHHmmss}-{8 hex}</c>; unique per tenant; stored on every encrypted row.</summary>
    public string KeyId { get; set; } = "";
    public byte[] WrappedKey { get; set; } = [];
    public string KekId { get; set; } = "";
    public DateTime ActivatedAt { get; set; }
    public DateTime? RetiredAt { get; set; }
}

public class TenantDataKeyConfiguration : IEntityTypeConfiguration<TenantDataKey>
{
    public void Configure(EntityTypeBuilder<TenantDataKey> b)
    {
        b.ToTable("TenantDataKey", "platform");
        b.Property(x => x.KeyId).HasMaxLength(100);
        b.Property(x => x.WrappedKey).HasColumnType("varbinary(512)");
        b.Property(x => x.KekId).HasMaxLength(200);
        b.Property(x => x.ActivatedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.RetiredAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.KeyId }).IsUnique();
        // The single-active-key invariant lives in the database, so concurrent first use cannot create two.
        b.HasIndex(x => x.TenantId).IsUnique().HasFilter("[RetiredAt] IS NULL").HasDatabaseName("UX_TenantDataKey_Active");
    }
}
