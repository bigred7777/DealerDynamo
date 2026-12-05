using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Conversion;

/// <summary>One uploaded conversion file for a rooftop, staged row by row in <see cref="ImportRow"/> until applied.</summary>
public class ImportBatch : RooftopEntity
{
    public ImportBatchKind Kind { get; set; }
    public ImportBatchStatus Status { get; set; }
    public string SourceSystem { get; set; } = "";
    public string FileName { get; set; } = "";
    public int RowCount { get; set; }
    public int ErrorCount { get; set; }
}

public class ImportBatchConfiguration : IEntityTypeConfiguration<ImportBatch>
{
    public void Configure(EntityTypeBuilder<ImportBatch> b)
    {
        b.ToTable("ImportBatch", "conversion", t =>
        {
            t.HasCheckConstraint("CK_ImportBatch_RowCount", "[RowCount] >= 0");
            t.HasCheckConstraint("CK_ImportBatch_ErrorCount", "[ErrorCount] >= 0");
        });
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SourceSystem).HasMaxLength(100);
        b.Property(x => x.FileName).HasMaxLength(260);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status });
    }
}
