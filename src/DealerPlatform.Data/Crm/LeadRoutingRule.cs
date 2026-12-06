using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// Which team takes a rooftop's new leads (Plan 3 Task 6). Active rules are tried in <see cref="Priority"/> order (lowest first); a
/// null match field matches anything. The first matching rule with an eligible team member takes the lead, round robin in UserId
/// order after <see cref="LastAssignedUserId"/> (and, when <see cref="AlsoAssignBdc"/>, after <see cref="LastBdcUserId"/> on
/// <see cref="BdcTeamId"/>). The cursors are written by <c>LeadRouter</c> under a row lock in the lead's transaction.
/// A team set on the rule is tenant-wide or at the rule's rooftop (checked by the API).
/// </summary>
public class LeadRoutingRule : RooftopEntity, ISoftDeletable
{
    public int Priority { get; set; }
    public LeadSourceCategory? MatchCategory { get; set; }
    public LeadType? MatchLeadType { get; set; }
    public Guid? MatchLeadSourceId { get; set; }
    public Guid TeamId { get; set; }
    public bool AlsoAssignBdc { get; set; }
    public Guid? BdcTeamId { get; set; }
    public Guid? LastAssignedUserId { get; set; }
    public Guid? LastBdcUserId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDeleted { get; set; }
}

public class LeadRoutingRuleConfiguration : IEntityTypeConfiguration<LeadRoutingRule>
{
    public void Configure(EntityTypeBuilder<LeadRoutingRule> b)
    {
        b.ToTable("LeadRoutingRule", "crm");
        b.Property(x => x.MatchCategory).AsStringEnum();
        b.Property(x => x.MatchLeadType).AsStringEnum();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<LeadSource>().WithMany().HasForeignKey(x => x.MatchLeadSourceId);
        b.HasOne<Team>().WithMany().HasForeignKey(x => x.TeamId);
        b.HasOne<Team>().WithMany().HasForeignKey(x => x.BdcTeamId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.LastAssignedUserId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.LastBdcUserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Priority })
            .IsUnique()
            .HasFilter("[IsDeleted] = 0")
            .HasDatabaseName("UX_LeadRoutingRule_Rooftop_Priority");
    }
}
