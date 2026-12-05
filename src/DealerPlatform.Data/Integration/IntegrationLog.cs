using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>Append-only log line of a run (the app has insert/select only).</summary>
public class IntegrationLog : TenantEntity
{
    public Guid RunId { get; set; }
    public DateTime At { get; set; }
    public LogLevel Level { get; set; }
    public string Message { get; set; } = "";
    public string? PayloadRef { get; set; }
}

public class IntegrationLogConfiguration : IEntityTypeConfiguration<IntegrationLog>
{
    public void Configure(EntityTypeBuilder<IntegrationLog> b)
    {
        b.ToTable("IntegrationLog", "integration");
        b.Property(x => x.Level).AsStringEnum();
        b.Property(x => x.At).HasColumnType("datetime2(3)");
        b.Property(x => x.Message).HasColumnType("nvarchar(max)");
        b.Property(x => x.PayloadRef).HasMaxLength(500);
        b.HasOne<IntegrationRun>().WithMany().HasForeignKey(x => x.RunId);
    }
}
