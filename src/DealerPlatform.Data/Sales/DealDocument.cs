using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Sales;

/// <summary>A generated form (buyer's order, RISC, odometer statement, privacy notice) and its e-sign status.</summary>
public class DealDocument : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public string DocumentType { get; set; } = "";
    public DocumentSignStatus SignStatus { get; set; }
    public DateTime GeneratedAt { get; set; }
    public DateTime? SignedAt { get; set; }
}

public class DealDocumentConfiguration : IEntityTypeConfiguration<DealDocument>
{
    public void Configure(EntityTypeBuilder<DealDocument> b)
    {
        b.ToTable("DealDocument", "sales");
        b.Property(x => x.DocumentType).HasMaxLength(40);
        b.Property(x => x.SignStatus).AsStringEnum();
        b.Property(x => x.GeneratedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SignedAt).HasColumnType("datetime2(3)");
        b.BelongsToDeal(x => x.DealId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
