using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Polymorphic timeline entry; must link to at least one of customer, lead or opportunity.</summary>
public class Activity : TenantEntity, ISoftDeletable
{
    public Guid? CustomerId { get; set; }
    public Guid? LeadId { get; set; }
    public Guid? OpportunityId { get; set; }
    public ActivityKind Kind { get; set; }
    public Direction? Direction { get; set; }
    public string? Outcome { get; set; }
    public int? DurationSeconds { get; set; }
    public string? RecordingRef { get; set; }
    public string? Body { get; set; }
    public Guid? UserId { get; set; }
    public DateTime OccurredAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class ActivityConfiguration : IEntityTypeConfiguration<Activity>
{
    public void Configure(EntityTypeBuilder<Activity> b)
    {
        b.ToTable("Activity", "crm", t => t.HasCheckConstraint("CK_Activity_Subject",
            "[CustomerId] IS NOT NULL OR [LeadId] IS NOT NULL OR [OpportunityId] IS NOT NULL"));
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Direction).AsStringEnum();
        b.Property(x => x.Outcome).HasMaxLength(200);
        b.Property(x => x.RecordingRef).HasMaxLength(400);
        b.Property(x => x.Body).HasColumnType("nvarchar(max)");
        b.Property(x => x.OccurredAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<Opportunity>().WithMany().HasForeignKey(x => x.OpportunityId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId);
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.OccurredAt });
        b.HasIndex(x => new { x.TenantId, x.LeadId, x.OccurredAt });
        b.HasIndex(x => new { x.TenantId, x.OpportunityId, x.OccurredAt });
        // The manager dashboard counts activities by time range (Plan 3 Task 17).
        b.HasIndex(x => new { x.TenantId, x.OccurredAt });
    }
}
