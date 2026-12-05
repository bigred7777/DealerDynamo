using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Platform;

/// <summary>File metadata attached to any entity; the bytes live in blob storage under <see cref="StorageKey"/>.</summary>
public class Attachment : TenantEntity
{
    public string EntityType { get; set; } = "";
    public Guid EntityId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public string StorageKey { get; set; } = "";
}

public class AttachmentConfiguration : IEntityTypeConfiguration<Attachment>
{
    public void Configure(EntityTypeBuilder<Attachment> b)
    {
        b.ToTable("Attachment", "platform");
        b.Property(x => x.EntityType).HasMaxLength(200);
        b.Property(x => x.FileName).HasMaxLength(260);
        b.Property(x => x.StorageKey).HasMaxLength(500);
        b.HasIndex(x => new { x.TenantId, x.EntityType, x.EntityId });
    }
}
