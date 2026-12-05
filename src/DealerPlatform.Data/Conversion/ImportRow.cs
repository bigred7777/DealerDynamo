using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Conversion;

public class ImportRow : TenantEntity
{
    public Guid BatchId { get; set; }
    public int RowNumber { get; set; }
    public string RawJson { get; set; } = "{}";
    public string? Errors { get; set; }
    /// <summary>Id of the entity created from this row once the batch is applied.</summary>
    public Guid? AppliedEntityId { get; set; }
}

public class ImportRowConfiguration : IEntityTypeConfiguration<ImportRow>
{
    public void Configure(EntityTypeBuilder<ImportRow> b)
    {
        b.ToTable("ImportRow", "conversion", t => t.HasCheckConstraint("CK_ImportRow_RawJson", "ISJSON([RawJson]) = 1"));
        b.Property(x => x.RawJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.Errors).HasColumnType("nvarchar(max)");
        b.HasOne<ImportBatch>().WithMany().HasForeignKey(x => x.BatchId);
        b.HasIndex(x => new { x.TenantId, x.BatchId, x.RowNumber }).IsUnique();
    }
}
