using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// A marketing campaign (Plan 3 Task 16). Rooftop-owned: the rooftop is the sender, its postal address goes in the email footer and its
/// zone is the quiet-hours rooftop zone. The audience is limited to the scheduling user's own stores (user decision U8): set when the
/// campaign is scheduled (and on every reschedule or edit while Scheduled). The channel (SMS or email) is the template's.
/// </summary>
public class Campaign : RooftopEntity, ISoftDeletable
{
    public string Name { get; set; } = "";
    public CampaignType Type { get; set; }
    public CampaignStatus Status { get; set; }
    public Guid? SegmentId { get; set; }
    /// <summary>
    /// The inline segment definition (when no <see cref="SegmentId"/>), or, once the audience is snapshotted, the definition the run used
    /// (so later edits to the segment don't rewrite history).
    /// </summary>
    public string? SegmentDefinitionJson { get; set; }
    public Guid? MessageTemplateId { get; set; }
    public DateTime? ScheduledAt { get; set; }
    /// <summary>U8: the scheduling user held <c>campaign.manage</c> at every rooftop of the tenant; customers without a primary rooftop are included.</summary>
    public bool AudienceAllRooftops { get; set; }
    /// <summary>U8: otherwise, a JSON array of the rooftop ids where the scheduling user held <c>campaign.manage</c> (customers whose primary rooftop is one of them).</summary>
    public string? AudienceRooftopIdsJson { get; set; }
    /// <summary>U8: the user whose permissions set the audience scope.</summary>
    public Guid? AudienceScopedBy { get; set; }
    /// <summary>
    /// User decision Q1: when the sending gate (entitlement, dealer switch, connection, liveness) first stopped a run of this campaign, by the
    /// send job's clock. Null while the gate is open: a run that resolves the gate open clears it. While it is set and less than
    /// <c>Crm:Campaigns:GateMaxWait</c> old, the campaign is paused (no recipient skipped); past it, the remaining recipients are skipped with
    /// the gate's reason (Plan 5 Task 3 fix round 1: except <c>tenant-inactive</c>, which pauses without limit while the dealer is Suspended and
    /// skips at once when it is Closed). Per campaign: the gate is evaluated for the campaign's own rooftop.
    /// </summary>
    public DateTime? GateBlockedSince { get; set; }
    /// <summary>
    /// Plan 5 Task 3 fix round 1: the gate reason of the latest blocked run while <see cref="GateBlockedSince"/> is set (null otherwise). A
    /// pause on <c>tenant-inactive</c> for a Suspended dealer has no time limit; when the campaign comes out of it into another block, that
    /// block starts its own <c>GateMaxWait</c> clock.
    /// </summary>
    public string? GateBlockedReason { get; set; }
    public bool IsDeleted { get; set; }
}

public class CampaignConfiguration : IEntityTypeConfiguration<Campaign>
{
    public void Configure(EntityTypeBuilder<Campaign> b)
    {
        b.ToTable("Campaign", "crm", t =>
        {
            t.HasCheckConstraint("CK_Campaign_SegmentDefinitionJson", "ISJSON([SegmentDefinitionJson]) = 1");
            t.HasCheckConstraint("CK_Campaign_AudienceRooftopIdsJson", "ISJSON([AudienceRooftopIdsJson]) = 1");
        });
        b.Property(x => x.AudienceRooftopIdsJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SegmentDefinitionJson).HasColumnType("nvarchar(max)");
        b.Property(x => x.ScheduledAt).HasColumnType("datetime2(3)");
        b.Property(x => x.GateBlockedSince).HasColumnType("datetime2(3)");
        b.Property(x => x.GateBlockedReason).HasMaxLength(64);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Segment>().WithMany().HasForeignKey(x => x.SegmentId);
        b.HasOne<MessageTemplate>().WithMany().HasForeignKey(x => x.MessageTemplateId);
    }
}
