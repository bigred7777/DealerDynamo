using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// A dealership person. People data encryption (spec E1, rollout step (c), Task 7): the name and address are stored only as ciphertext under
/// the dealership's data key, with a fingerprint of the address for uniqueness and lookup; the application never reads or writes the plain
/// <c>Email</c> and <c>DisplayName</c> columns, which stay in the table (defaults <c>N''</c>) until Task 8 drops them. Only the people core
/// (<c>DealerPlatform.Security.People</c>) reads or writes the four people properties.
/// </summary>
public class User : TenantEntity, IAudited
{
    public UserStatus Status { get; set; }
    /// <summary>
    /// Subject claim from the identity provider; globally unique, enforced by platform.IdentityRoute. Set only by
    /// platform.usp_LinkIdentity (dp_platform, ruling R14): users are inserted unlinked (trg_User_InsertGuard) and dp_app may not
    /// update the column (security.ColumnDeny).
    /// </summary>
    public string? IdentityProviderSubject { get; set; }

    /// <summary>
    /// The person's address under the dealership's data key (AES-256-GCM, bound to tenant, purpose <c>platform.User.Email</c> and this
    /// person's <see cref="Entity.Id"/>). Required.
    /// </summary>
    public required byte[] EmailEncrypted { get; set; }

    /// <summary>The person's name under the dealership's data key, bound like <see cref="EmailEncrypted"/> (purpose <c>platform.User.DisplayName</c>).</summary>
    public required byte[] DisplayNameEncrypted { get; set; }

    /// <summary>The data key both encrypted columns were written under.</summary>
    public required string EncryptionKeyId { get; set; }

    /// <summary>HMAC-SHA256 of the normalised address under the dealership's fingerprint key; unique per dealership.</summary>
    public required byte[] EmailFingerprint { get; set; }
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
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.IdentityProviderSubject).HasMaxLength(200);
        b.Property(x => x.EmailEncrypted).HasColumnType("varbinary(max)").IsRequired();
        b.Property(x => x.DisplayNameEncrypted).HasColumnType("varbinary(max)").IsRequired();
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100).IsRequired();
        b.Property(x => x.EmailFingerprint).HasColumnType("binary(32)").IsRequired();
        // One address per dealership: the fingerprint is unique (rollout step (c): every person has one, so the index has no filter).
        b.HasIndex(x => new { x.TenantId, x.EmailFingerprint }).IsUnique().HasDatabaseName("UX_User_Tenant_EmailFingerprint");
    }
}
