using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Campaign : TenantEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public CampaignType Type { get; set; }
    public CampaignStatus Status { get; set; }
    public Guid? SegmentId { get; set; }
    /// <summary>Snapshot of the segment definition used for this run (so later edits to the segment don't rewrite history).</summary>
    public string? SegmentDefinitionJson { get; set; }
    public Guid? MessageTemplateId { get; set; }
    public DateTime? ScheduledAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> b)
    {
        b.ToTable("Campaign", "crm", t => t.HasCheckConstraint("CK_Campaign_SegmentDefinitionJson", "ISJSON([SegmentDefinitionJson]) = 1"));
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SegmentDefinitionJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.ScheduledAt).HasColumnType("datetime2(3)");
        b.HasOne<Segment>().WithMany().HasForeignKey(x => x.SegmentId);
        b.HasOne<MessageTemplate>().WithMany().HasForeignKey(x => x.MessageTemplateId);
    }
}
