using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>One sync execution of a connection.</summary>
public class IntegrationRun : TenantEntity
{
    public Guid ConnectionId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public RunStatus Status { get; set; }
    public int RecordsProcessed { get; set; }
    public int ErrorCount { get; set; }
    /// <summary>Reference to the stored payload (blob key), not the payload.</summary>
    public string? PayloadRef { get; set; }
}

public class IntegrationRunConfiguration : IEntityTypeConfiguration<IntegrationRun>
{
    public void Configure(EntityTypeBuilder<IntegrationRun> b)
    {
        b.ToTable("IntegrationRun", "integration");
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.StartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.FinishedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.PayloadRef).HasMaxLength(500);
        b.HasOne<IntegrationConnection>().WithMany().HasForeignKey(x => x.ConnectionId);
        b.HasIndex(x => new { x.TenantId, x.ConnectionId, x.StartedAt });
    }
}
