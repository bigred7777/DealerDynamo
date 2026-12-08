using DealerPlatform.Data.Common;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// Sent units of one rooftop and channel in one monthly period (Plan 4 Task 7, spec 7.6): SMS in segments, email one per message. One row
/// per (tenant, rooftop, channel, period) (<c>UX_MessageUsage_Period</c>; a null <see cref="RooftopId"/> is the tenant-level row, used only
/// for a send with no rooftop). Incremented only by <c>UsageMeter</c>, in the transaction that settles a send as Sent, with one atomic
/// <c>UPDATE … OUTPUT</c>. Not audited (a counter); manifest ReadWrite. Holds no personal data.
/// </summary>
public class MessageUsage : TenantEntity
{
    /// <summary>The rooftop whose sends are counted; null only for the tenant-level row.</summary>
    public Guid? RooftopId { get; set; }

    public ProviderChannel Channel { get; set; }

    /// <summary>The first day of the period's month in the rooftop's zone (the period starts there at local 00:00).</summary>
    public DateOnly PeriodStart { get; set; }

    /// <summary>Units sent in the period (SMS segments, or emails).</summary>
    public int Units { get; set; }

    /// <summary>When usage first reached 80% of the allowance in this period (its alert fired then); null before that.</summary>
    public DateTime? Alerted80At { get; set; }

    /// <summary>When usage first reached 100% of the allowance in this period (its alert fired then); null before that.</summary>
    public DateTime? Alerted100At { get; set; }
}

public class MessageUsageConfiguration : IEntityTypeConfiguration<MessageUsage>
{
    public void Configure(EntityTypeBuilder<MessageUsage> b)
    {
        b.ToTable("MessageUsage", "crm", t => t.HasCheckConstraint("CK_MessageUsage_Units", "[Units] >= 0"));
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.PeriodStart).HasColumnType("date");
        b.Property(x => x.Alerted80At).HasColumnType("datetime2(3)");
        b.Property(x => x.Alerted100At).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        // No filter: the tenant-level row (RooftopId null) is unique per channel and period too.
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Channel, x.PeriodStart }, "UX_MessageUsage_Period").IsUnique().HasFilter(null);
    }
}
