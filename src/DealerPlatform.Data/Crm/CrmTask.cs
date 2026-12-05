using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Table crm.Task. The class is CrmTask so it never collides with System.Threading.Tasks.Task.</summary>
public class CrmTask : TenantEntity, ISoftDeletable
{
    public Guid? AssignedUserId { get; set; }
    public string Title { get; set; } = "";
    public string? Notes { get; set; }
    public DateTime? DueAt { get; set; }
    public TaskType Type { get; set; }
    public TaskPriority Priority { get; set; }
    public TaskStatus Status { get; set; }
    public DateTime? CompletedAt { get; set; }
    public Guid? CustomerId { get; set; }
    public Guid? LeadId { get; set; }
    public Guid? OpportunityId { get; set; }
    /// <summary>The sales process step that generated this task, if any.</summary>
    public Guid? ProcessStepId { get; set; }
    public bool IsDeleted { get; set; }
}

public class CrmTaskConfiguration : IEntityTypeConfiguration<CrmTask>
{
    public void Configure(EntityTypeBuilder<CrmTask> b)
    {
        b.ToTable("Task", "crm", t => t.HasCheckConstraint("CK_Task_Subject",
            "[CustomerId] IS NOT NULL OR [LeadId] IS NOT NULL OR [OpportunityId] IS NOT NULL"));
        b.Property(x => x.Title).HasMaxLength(200);
        b.Property(x => x.Notes).HasMaxLength(500);
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Priority).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.DueAt).HasColumnType("datetime2(3)");
        b.Property(x => x.CompletedAt).HasColumnType("datetime2(3)");
        b.HasOne<User>().WithMany().HasForeignKey(x => x.AssignedUserId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<Opportunity>().WithMany().HasForeignKey(x => x.OpportunityId);
        b.HasOne<SalesProcessStep>().WithMany().HasForeignKey(x => x.ProcessStepId);
        b.HasIndex(x => new { x.TenantId, x.AssignedUserId, x.Status, x.DueAt });
    }
}
