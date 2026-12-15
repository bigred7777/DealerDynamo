using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Identity;

/// <summary>
/// An invitation for one <c>platform.User</c> to create its account (table <c>identity.Invite</c>). Written only by
/// <c>identity.usp_CreateInviteV2</c> (script 117; dp_app/dp_platform, ownership chaining) and consumed by
/// <c>platform.usp_AcceptInviteLinkV2</c> (script 118; dp_identity). Their predecessors <c>usp_CreateInvite</c> and
/// <c>usp_AcceptInviteLink</c> (108, 109) are no longer called by the application (applied migrations still run them). Carries a TenantId but is outside RLS (in <c>security.RlsExclusion</c>, ProcOnly for dp_app): dp_identity reads it
/// before any tenant is known. Only the SHA-256 of the raw token is stored; the raw token is returned once, to be emailed.
/// </summary>
public class IdentityInvite
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    public Guid Id { get; set; }

    /// <summary>SHA-256 of the 32-byte raw token.</summary>
    public byte[] TokenHash { get; set; } = [];

    public Guid TenantId { get; set; }

    public Guid UserId { get; set; }

    /// <summary>The user's address when the invite was created; the account gets this address, and the invite is void if the user's address changes.</summary>
    public string Email { get; set; } = "";

    /// <summary>
    /// The person's address fingerprint when the invite was created (<c>identity.usp_CreateInviteV2</c>); null for invites made before the
    /// person was converted, or by <c>identity.usp_CreateInvite</c>. Acceptance compares it where present.
    /// </summary>
    public byte[]? EmailFingerprint { get; set; }

    public DateTime ExpiresAt { get; set; }

    public DateTime? UsedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}

public class IdentityInviteConfiguration : IEntityTypeConfiguration<IdentityInvite>
{
    public void Configure(EntityTypeBuilder<IdentityInvite> b)
    {
        b.ToTable("Invite");
        b.HasKey(x => x.Id);
        b.Property(x => x.TokenHash).HasColumnType("varbinary(32)").IsRequired();
        b.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("UX_Invite_TokenHash");
        b.HasIndex(x => new { x.TenantId, x.UserId }).HasDatabaseName("IX_Invite_Tenant_User");
        b.Property(x => x.Email).HasMaxLength(320).IsRequired();
        b.Property(x => x.EmailFingerprint).HasColumnType("binary(32)");
        b.Property(x => x.ExpiresAt).HasColumnType("datetime2(3)").HasConversion<UtcDateTimeConverter>();
        b.Property(x => x.UsedAt).HasColumnType("datetime2(3)").HasConversion<NullableUtcDateTimeConverter>();
        b.Property(x => x.CreatedAt).HasColumnType("datetime2(3)").HasConversion<UtcDateTimeConverter>();
    }
}
