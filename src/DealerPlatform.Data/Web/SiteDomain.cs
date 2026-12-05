using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Web;

/// <summary>
/// A hostname claimed by a site. <see cref="Hostname"/> is stored lower-case (CHECK). Trigger web.trg_SiteDomain_Route copies the
/// domain into web.HostnameRoute only while <see cref="VerifiedAt"/> is set and the row is not deleted; lookups go through
/// web.usp_ResolveSiteByHostname. Verification is privileged (ruling R14): rows are inserted unverified (trg_SiteDomain_InsertGuard),
/// dp_app may not update <see cref="VerifiedAt"/> or <see cref="Hostname"/> (security.ColumnDeny), and web.usp_VerifySiteDomain
/// (dp_platform only) sets <see cref="VerifiedAt"/>. Soft-deleting the domain or its site clears <see cref="VerifiedAt"/> (ruling R18),
/// so an undelete never revives a route by itself.
/// </summary>
public class SiteDomain : TenantEntity, ISoftDeletable
{
    public Guid SiteId { get; set; }
    public string Hostname { get; set; } = "";
    public bool IsPrimary { get; set; }
    /// <summary>Set once DNS ownership is proved (Plan 4), only by web.usp_VerifySiteDomain.</summary>
    public DateTime? VerifiedAt { get; set; }
    public TlsStatus TlsStatus { get; set; }
    public bool IsDeleted { get; set; }
}

public class SiteDomainConfiguration : IEntityTypeConfiguration<SiteDomain>
{
    public void Configure(EntityTypeBuilder<SiteDomain> b)
    {
        b.ToTable("SiteDomain", "web", t =>
        {
            t.HasTrigger("trg_SiteDomain_Route");
            t.HasTrigger("trg_SiteDomain_InsertGuard");
            // The database default collation is case-insensitive, so compare with a binary collation.
            t.HasCheckConstraint("CK_SiteDomain_Hostname_LowerCase", "[Hostname] = LOWER([Hostname]) COLLATE Latin1_General_100_BIN2");
        });
        b.Property(x => x.Hostname).HasMaxLength(253);
        b.Property(x => x.VerifiedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.TlsStatus).AsStringEnum();
        b.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        // One verified owner per hostname worldwide; unverified claims never block anyone (they are not routed), but a tenant cannot claim twice.
        b.HasIndex(x => x.Hostname).IsUnique().HasFilter("[IsDeleted] = 0 AND [VerifiedAt] IS NOT NULL").HasDatabaseName("UX_SiteDomain_Hostname_Verified");
        b.HasIndex(x => new { x.TenantId, x.Hostname }).IsUnique().HasFilter("[IsDeleted] = 0").HasDatabaseName("UX_SiteDomain_Tenant_Hostname");
        b.HasIndex(x => new { x.TenantId, x.SiteId }).IsUnique().HasFilter("[IsPrimary] = 1 AND [IsDeleted] = 0").HasDatabaseName("UX_SiteDomain_Primary");
    }
}
