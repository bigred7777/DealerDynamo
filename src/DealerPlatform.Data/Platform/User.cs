using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

public class User : TenantEntity
{
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public UserStatus Status { get; set; }
    /// <summary>Subject claim from the identity provider; globally unique, enforced by platform.IdentityRoute.</summary>
    public string? IdentityProviderSubject { get; set; }
}

public class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> b)
    {
        b.ToTable("User", "platform", t => t.HasTrigger("trg_User_IdentityRoute"));
        b.Property(x => x.Email).HasMaxLength(320);
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.IdentityProviderSubject).HasMaxLength(200);
        b.HasIndex(x => new { x.TenantId, x.Email }).IsUnique();
    }
}
