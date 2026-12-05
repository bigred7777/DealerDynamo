using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>
/// Pre-tenant hostname routing, maintained only by trigger web.trg_SiteDomain_Route and read through web.usp_ResolveSiteByHostname.
/// Mapped so the migration creates it; the application never touches it (ProcOnly, outside RLS).
/// </summary>
public class HostnameRoute
{
    public string Hostname { get; set; } = "";
    public Guid TenantId { get; set; }
    public Guid SiteId { get; set; }
    /// <summary>The SiteDomain this route mirrors, so the trigger can retire it when that row changes.</summary>
    public Guid SiteDomainId { get; set; }
}

public class HostnameRouteConfiguration : IEntityTypeConfiguration<HostnameRoute>
{
    public void Configure(EntityTypeBuilder<HostnameRoute> b)
    {
        b.ToTable("HostnameRoute", "web");
        b.HasKey(x => x.Hostname);
        b.Property(x => x.Hostname).HasMaxLength(253);
        b.HasIndex(x => x.SiteDomainId);
    }
}
