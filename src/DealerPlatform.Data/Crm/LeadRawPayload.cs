using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>The lead exactly as received (ADF/XML or JSON), kept for disputes and reprocessing.</summary>
public class LeadRawPayload : TenantEntity, ISoftDeletable
{
    public string Format { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTime ReceivedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class LeadRawPayloadConfiguration : IEntityTypeConfiguration<LeadRawPayload>
{
    public void Configure(EntityTypeBuilder<LeadRawPayload> b)
    {
        b.ToTable("LeadRawPayload", "crm");
        b.Property(x => x.Format).HasMaxLength(32);
        b.Property(x => x.Payload).HasColumnType("nvarchar(max)");
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
    }
}
