using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>Maps one of our entities to an id in an outside system (OEM dealer ids, lender app ids, legacy DMS numbers).</summary>
public class ExternalReference : TenantEntity
{
    public string System { get; set; } = "";
    public string ExternalType { get; set; } = "";
    public string ExternalId { get; set; } = "";
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
}

public class ExternalReferenceConfiguration : IEntityTypeConfiguration<ExternalReference>
{
    public void Configure(EntityTypeBuilder<ExternalReference> b)
    {
        b.ToTable("ExternalReference", "integration");
        b.Property(x => x.System).HasMaxLength(100);
        b.Property(x => x.ExternalType).HasMaxLength(100);
        b.Property(x => x.ExternalId).HasMaxLength(200);
        b.Property(x => x.EntityType).HasMaxLength(200);
        b.HasIndex(x => new { x.TenantId, x.System, x.ExternalType, x.ExternalId }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.EntityType, x.EntityId });
    }
}
