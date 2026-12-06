using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Where a <see cref="PossibleRevocation"/> stands (Plan 3 Task 12, ruling R35).</summary>
public enum PossibleRevocationStatus { Open, Confirmed, Dismissed, AutoConverted }

/// <summary>
/// What raised a <see cref="PossibleRevocation"/> (Task 12 fix round 1, user decision U6). Only <see cref="Phrase"/> flags (a revocation
/// phrase in a long message, or a demoted one) auto-convert to an opt-out after two business days; the others escalate to managers and
/// stay Open until staff resolve them.
/// </summary>
public enum PossibleRevocationTrigger { Phrase, Word, WrongNumber, WhoIsThis }

/// <summary>
/// A possible revocation of consent (Tier 3 of the opt-out detector; user decision U4, ruling R35): an inbound message that might mean
/// "stop contacting me" but is not explicit enough to opt out automatically. Writes no consent row by itself. While it is
/// <see cref="PossibleRevocationStatus.Open"/>, <c>ConsentPolicy</c> refuses Automated and Marketing sends to
/// (<see cref="Channel"/>, <see cref="ContactPoint"/>) with <c>possible-revocation-pending</c>; staff confirm it (an OptOut) or dismiss it
/// (with a reason), and a job auto-converts it to an OptOut two business days after detection. At most one Open record per (tenant,
/// channel, point): filtered unique index <c>UX_PossibleRevocation_Open_Point</c>. Rooftop scope comes from the flagged message's
/// conversation. Audited (dismissals and confirmations are in the trail). Grant ReadWrite (never deleted). Fix round 1 (U6): only
/// <see cref="PossibleRevocationTrigger.Phrase"/> flags auto-convert; the others get <see cref="EscalatedAt"/> and stay Open.
/// </summary>
public class PossibleRevocation : TenantEntity, IAudited
{
    /// <summary>Normalised (E.164 phone or lower-cased email), as consent rows store it.</summary>
    public string ContactPoint { get; set; } = "";
    public ContactChannel Channel { get; set; }
    public Guid? CustomerId { get; set; }
    /// <summary>The inbound message that raised the flag.</summary>
    public Guid MessageId { get; set; }
    public DateTime DetectedAt { get; set; }
    public PossibleRevocationStatus Status { get; set; }
    /// <summary>The staff user who confirmed or dismissed it; null for automatic resolutions.</summary>
    public Guid? ResolvedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? DismissReason { get; set; }
    /// <summary>What raised it (fix round 1, U6). Only <see cref="PossibleRevocationTrigger.Phrase"/> auto-converts.</summary>
    public PossibleRevocationTrigger Trigger { get; set; }
    /// <summary>When a non-phrase flag reached its two-business-day mark and was escalated to managers (it stays Open).</summary>
    public DateTime? EscalatedAt { get; set; }
}

public class PossibleRevocationConfiguration : IEntityTypeConfiguration<PossibleRevocation>
{
    public const int MaxDismissReasonLength = 500;

    public void Configure(EntityTypeBuilder<PossibleRevocation> b)
    {
        b.ToTable("PossibleRevocation", "crm");
        b.Property(x => x.ContactPoint).HasMaxLength(320);
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.DetectedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ResolvedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.DismissReason).HasMaxLength(MaxDismissReasonLength);
        b.Property(x => x.Trigger).AsStringEnum();
        b.Property(x => x.EscalatedAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId);
        b.HasIndex(x => new { x.TenantId, x.Channel, x.ContactPoint }).IsUnique()
            .HasFilter("[Status] = N'Open'").HasDatabaseName("UX_PossibleRevocation_Open_Point");
        b.HasIndex(x => new { x.TenantId, x.Status, x.DetectedAt });
    }
}
