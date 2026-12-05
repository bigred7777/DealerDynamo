using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class SalesProcessStep : TenantEntity, ISoftDeletable
{
    public Guid SalesProcessId { get; set; }
    public int Sequence { get; set; }
    public TaskType StepType { get; set; }
    /// <summary>Minutes after enrollment (or the previous step) when the step is due.</summary>
    public int OffsetMinutes { get; set; }
    public string? Title { get; set; }
    public Guid? MessageTemplateId { get; set; }
    public bool IsDeleted { get; set; }
}

public class SalesProcessStepConfiguration : IEntityTypeConfiguration<SalesProcessStep>
{
    public void Configure(EntityTypeBuilder<SalesProcessStep> b)
    {
        b.ToTable("SalesProcessStep", "crm");
        b.Property(x => x.StepType).AsStringEnum();
        b.Property(x => x.Title).HasMaxLength(200);
        b.HasOne<SalesProcess>().WithMany().HasForeignKey(x => x.SalesProcessId);
        b.HasOne<MessageTemplate>().WithMany().HasForeignKey(x => x.MessageTemplateId);
        b.HasIndex(x => new { x.TenantId, x.SalesProcessId, x.Sequence }).IsUnique().HasFilter("[IsDeleted] = 0");
    }
}
