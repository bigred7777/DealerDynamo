using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>Consumer-side de-duplication: one row per (MessageId, Consumer) handled.</summary>
public class InboxMessage : TenantEntity
{
    public Guid MessageId { get; set; }
    public string Consumer { get; set; } = "";
    public DateTime ProcessedAt { get; set; }
}

public class InboxMessageConfiguration : IEntityTypeConfiguration<InboxMessage>
{
    public void Configure(EntityTypeBuilder<InboxMessage> b)
    {
        b.ToTable("InboxMessage", "platform");
        b.Property(x => x.ProcessedAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.MessageId, x.Consumer }).IsUnique();
    }
}
