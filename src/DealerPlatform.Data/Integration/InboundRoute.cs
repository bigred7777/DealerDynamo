using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// Pre-tenant inbound routing, maintained only by trigger integration.trg_InboundAddress_Route and read through
/// integration.usp_ResolveInbound. Mapped so the migration creates it; the application never touches it (ProcOnly, outside RLS).
/// </summary>
public class InboundRoute
{
    public InboundAddressKind Kind { get; set; }
    public string Address { get; set; } = "";
    public Guid TenantId { get; set; }
    public Guid RooftopId { get; set; }
    public Guid InboundAddressId { get; set; }
}

public class InboundRouteConfiguration : IEntityTypeConfiguration<InboundRoute>
{
    public void Configure(EntityTypeBuilder<InboundRoute> b)
    {
        b.ToTable("InboundRoute", "integration");
        b.HasKey(x => new { x.Kind, x.Address });
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Address).HasMaxLength(320);
        b.HasIndex(x => x.InboundAddressId);
    }
}
