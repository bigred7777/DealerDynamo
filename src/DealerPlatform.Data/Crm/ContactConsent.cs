using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// Append-only (grant ReadInsert, no ISoftDeletable). Consent attaches to a contact point; the latest row per
/// (TenantId, Channel, ContactPoint) wins. See <see cref="ConsentQueries"/>.
/// </summary>
public class ContactConsent : TenantEntity, IAudited
{
    /// <summary>
    /// The customer the point belonged to when the row was written, when there was exactly one; null when it is nobody's yet or is
    /// shared (Task 12: an unknown sender's STOP still opts the number out). Consent itself belongs to the contact point.
    /// </summary>
    public Guid? CustomerId { get; set; }
    public ContactChannel Channel { get; set; }
    /// <summary>Normalized E.164 phone number or lower-cased email address.</summary>
    public string ContactPoint { get; set; } = "";
    public ConsentStatus Status { get; set; }
    public string Source { get; set; } = "";
    public DateTime CapturedAt { get; set; }
    public string? EvidenceRef { get; set; }
    /// <summary>How the consent was obtained; set by the recording code path (R31), never by a caller. Not meaningful for opt-outs.</summary>
    public ConsentBasis Basis { get; set; }
    /// <summary>
    /// Who captured the consent (Plan 4 Task 8): set by the recording code path, never by a caller. Rows written before the column existed
    /// were backfilled from <see cref="Source"/> and <see cref="EvidenceRef"/> (migration <c>CrmConsentCapturedBy</c>). Not meaningful for
    /// opt-outs (always <c>Dealer</c>).
    /// </summary>
    public ConsentCapturedBy CapturedBy { get; set; }
}

public class ContactConsentConfiguration : IEntityTypeConfiguration<ContactConsent>
{
    public void Configure(EntityTypeBuilder<ContactConsent> b)
    {
        b.ToTable("ContactConsent", "crm");
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.Basis).HasColumnName("ConsentBasis").AsStringEnum();
        b.Property(x => x.CapturedBy).AsStringEnum();
        b.Property(x => x.ContactPoint).HasMaxLength(320);
        b.Property(x => x.Source).HasMaxLength(100);
        b.Property(x => x.EvidenceRef).HasMaxLength(400);
        b.Property(x => x.CapturedAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasIndex(x => new { x.TenantId, x.Channel, x.ContactPoint, x.CapturedAt })
            .IsDescending(false, false, false, true);
    }
}

public static class ConsentQueries
{
    /// <summary>
    /// The effective consent: the newest row per (TenantId, Channel, ContactPoint). Ties on CapturedAt go to the later-created row; a full
    /// tie (same CapturedAt and CreatedAt) to an <c>OptOut</c>, then to the larger id in SQL Server's uniqueidentifier order. The CRM
    /// consent policy (<c>ConsentPolicy.Check</c>) orders the same way, so the customer 360 and sending always agree.
    /// </summary>
    public static IQueryable<ContactConsent> LatestPerContactPoint(IQueryable<ContactConsent> consents)
        => consents.Where(c => !consents.Any(n =>
            n.TenantId == c.TenantId && n.Channel == c.Channel && n.ContactPoint == c.ContactPoint
            && (n.CapturedAt > c.CapturedAt
                || (n.CapturedAt == c.CapturedAt && n.CreatedAt > c.CreatedAt)
                || (n.CapturedAt == c.CapturedAt && n.CreatedAt == c.CreatedAt && n.Status == ConsentStatus.OptOut && c.Status != ConsentStatus.OptOut)
                || (n.CapturedAt == c.CapturedAt && n.CreatedAt == c.CreatedAt && n.Status == c.Status && n.Id.CompareTo(c.Id) > 0))));
}
