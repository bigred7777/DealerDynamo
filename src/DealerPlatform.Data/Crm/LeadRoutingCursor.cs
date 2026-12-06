using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public enum RoutingCursorKind { Sales, Bdc }

/// <summary>
/// A routing rule's round-robin cursor (ruling R22): the last user <c>LeadRouter</c> picked for the rule's sales team
/// (<see cref="RoutingCursorKind.Sales"/>) or BDC team (<see cref="RoutingCursorKind.Bdc"/>). Kept off <see cref="LeadRoutingRule"/>
/// so routing never changes the rule's RowVersion (an admin's ETag). Written only by the router, under the rule row's UPDLOCK, and
/// created on the first pick (insert-if-absent), so a rule with no row simply has no cursor yet.
/// </summary>
public class LeadRoutingCursor : TenantEntity
{
    public Guid RuleId { get; set; }
    public RoutingCursorKind Kind { get; set; }
    public Guid LastUserId { get; set; }
}

public class LeadRoutingCursorConfiguration : IEntityTypeConfiguration<LeadRoutingCursor>
{
    public void Configure(EntityTypeBuilder<LeadRoutingCursor> b)
    {
        b.ToTable("LeadRoutingCursor", "crm");
        b.Property(x => x.Kind).AsStringEnum();
        b.HasOne<LeadRoutingRule>().WithMany().HasForeignKey(x => x.RuleId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.LastUserId);
        b.HasIndex(x => new { x.TenantId, x.RuleId, x.Kind }).IsUnique().HasDatabaseName("UX_LeadRoutingCursor_Rule_Kind");
    }
}
