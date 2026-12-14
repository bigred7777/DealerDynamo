using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class User : TenantEntity, IAudited
{
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public UserStatus Status { get; set; }
    /// <summary>
    /// Subject claim from the identity provider; globally unique, enforced by platform.IdentityRoute. Set only by
    /// platform.usp_LinkIdentity (dp_platform, ruling R14): users are inserted unlinked (trg_User_InsertGuard) and dp_app may not
    /// update the column (security.ColumnDeny).
    /// </summary>
    public string? IdentityProviderSubject { get; set; }

    /// <summary>
    /// People data encryption (rollout step (a), nullable until step (c)): <see cref="Email"/> under the dealership's data key
    /// (AES-256-GCM, bound to tenant, column <c>platform.User.Email</c> and this person's <see cref="Entity.Id"/>). Nothing reads or writes it yet.
    /// </summary>
    public byte[]? EmailEncrypted { get; set; }

    /// <summary><see cref="DisplayName"/> under the dealership's data key, bound like <see cref="EmailEncrypted"/> (purpose <c>platform.User.DisplayName</c>).</summary>
    public byte[]? DisplayNameEncrypted { get; set; }

    /// <summary>The data key both encrypted columns were written under.</summary>
    public string? EncryptionKeyId { get; set; }

    /// <summary>HMAC-SHA256 of the normalised address under the dealership's fingerprint key; unique per dealership where present.</summary>
    public byte[]? EmailFingerprint { get; set; }
}

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("User", "platform", t =>
        {
            t.HasTrigger("trg_User_IdentityRoute");
            t.HasTrigger("trg_User_InsertGuard");
        });
        b.Property(x => x.Email).HasMaxLength(320);
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.IdentityProviderSubject).HasMaxLength(200);
        b.HasIndex(x => new { x.TenantId, x.Email }).IsUnique();
        b.Property(x => x.EmailEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.DisplayNameEncrypted).HasColumnType("varbinary(max)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.Property(x => x.EmailFingerprint).HasColumnType("binary(32)");
        // Filtered: people not converted yet have no fingerprint, and any number of them may coexist.
        b.HasIndex(x => new { x.TenantId, x.EmailFingerprint }).IsUnique().HasFilter("[EmailFingerprint] IS NOT NULL")
            .HasDatabaseName("UX_User_Tenant_EmailFingerprint");
    }
}
