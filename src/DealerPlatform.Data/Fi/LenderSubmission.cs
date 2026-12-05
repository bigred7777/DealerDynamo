using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Fi;

/// <summary>A deal's application sent to a lender, with the decision and contract-in-transit status.</summary>
public class LenderSubmission : RooftopEntity, IAudited
{
    public Guid DealId { get; set; }
    public Guid LenderId { get; set; }
    public SubmissionStatus Status { get; set; }
    public DateTime SubmittedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? StipulationsJson { get; set; }
    public string? ExternalReference { get; set; }
}

public class LenderSubmissionConfiguration : IEntityTypeConfiguration<LenderSubmission>
{
    public void Configure(EntityTypeBuilder<LenderSubmission> b)
    {
        b.ToTable("LenderSubmission", "fi", t =>
            t.HasCheckConstraint("CK_LenderSubmission_StipulationsJson", "ISJSON([StipulationsJson]) = 1"));
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SubmittedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.DecidedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ExternalReference).HasMaxLength(100);
        b.BelongsToDeal(x => x.DealId);
        b.HasOne<Lender>().WithMany().HasForeignKey(x => x.LenderId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
        b.HasIndex(x => new { x.TenantId, x.LenderId });
    }
}
