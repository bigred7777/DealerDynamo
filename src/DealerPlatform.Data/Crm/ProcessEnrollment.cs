using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class ProcessEnrollment : TenantEntity, ISoftDeletable
{
    public Guid SalesProcessId { get; set; }
    public Guid? LeadId { get; set; }
    public Guid? OpportunityId { get; set; }
    public Guid? CurrentStepId { get; set; }
    /// <summary>
    /// Plan 3 Task 13 fix round 1: when <see cref="CurrentStepId"/> is due (UTC). Usually <c>EnrolledAt + OffsetMinutes</c>, but later after
    /// a quiet-hours or possible-revocation hold (the step spacing is kept). The step job never runs the step before it.
    /// </summary>
    public DateTime? CurrentStepDueAt { get; set; }
    public EnrollmentStatus Status { get; set; }
    public string? StopReason { get; set; }
    public DateTime EnrolledAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class ProcessEnrollmentConfiguration : IEntityTypeConfiguration<ProcessEnrollment>
{
    public void Configure(EntityTypeBuilder<ProcessEnrollment> b)
    {
        b.ToTable("ProcessEnrollment", "crm", t => t.HasCheckConstraint("CK_ProcessEnrollment_Subject",
            "[LeadId] IS NOT NULL OR [OpportunityId] IS NOT NULL"));
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.StopReason).HasMaxLength(200);
        b.Property(x => x.EnrolledAt).HasColumnType("datetime2(3)");
        b.Property(x => x.CurrentStepDueAt).HasColumnType("datetime2(3)");
        b.HasOne<SalesProcess>().WithMany().HasForeignKey(x => x.SalesProcessId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<Opportunity>().WithMany().HasForeignKey(x => x.OpportunityId);
        b.HasOne<SalesProcessStep>().WithMany().HasForeignKey(x => x.CurrentStepId);
        // Plan 3 Task 13: at most one Active enrollment per lead (the enrollment service checks first; this is the backstop).
        b.HasIndex(x => new { x.TenantId, x.LeadId }, "UX_ProcessEnrollment_Lead_Active").IsUnique()
            .HasFilter("[Status] = N'Active' AND [LeadId] IS NOT NULL AND [IsDeleted] = 0");
    }
}
