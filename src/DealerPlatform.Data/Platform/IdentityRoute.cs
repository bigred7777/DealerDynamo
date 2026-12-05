using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>
/// Pre-tenant login routing, maintained only by trigger platform.trg_User_IdentityRoute and read through
/// platform.usp_ResolveIdentity. Mapped so the migration creates it; the application never writes it.
/// </summary>
public class IdentityRoute
{
    public string IdentityProviderSubject { get; set; } = "";
    public Guid TenantId { get; set; }
    public Guid UserId { get; set; }
}

public class IdentityRouteConfiguration : IEntityTypeConfiguration<IdentityRoute>
{
    public void Configure(EntityTypeBuilder<IdentityRoute> b)
    {
        b.ToTable("IdentityRoute", "platform");
        b.HasKey(x => x.IdentityProviderSubject);
        b.Property(x => x.IdentityProviderSubject).HasMaxLength(200);
    }
}
