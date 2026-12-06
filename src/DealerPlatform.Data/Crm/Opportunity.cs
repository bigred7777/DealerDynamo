using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>Audited (final review): salesperson and stage changes decide commission. No property needs redacting.</summary>
public class Opportunity : RooftopEntity, ISoftDeletable, IAudited
{
    public Guid CustomerId { get; set; }
    public Guid? LeadId { get; set; }
    public OpportunityStage Stage { get; set; }
    public Guid? SalespersonId { get; set; }
    public Guid? ManagerId { get; set; }
    public DateOnly? ExpectedCloseDate { get; set; }
    public string? LostReason { get; set; }
    /// <summary>Set once desked. FK (TenantId, RooftopId, DealId) → sales.Deal, so it can't point at another rooftop's deal.</summary>
    public Guid? DealId { get; set; }
    /// <summary>When the opportunity reached Sold or Lost (UTC).</summary>
    public DateTime? ClosedAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class OpportunityConfiguration : IEntityTypeConfiguration<Opportunity>
{
    public void Configure(EntityTypeBuilder<Opportunity> b)
    {
        b.ToTable("Opportunity", "crm");
        b.Property(x => x.Stage).AsStringEnum();
        b.Property(x => x.LostReason).HasMaxLength(200);
        b.Property(x => x.ClosedAt).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.SalespersonId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.ManagerId);
        b.HasOne<Deal>().WithMany().HasForeignKey(x => new { x.TenantId, x.RooftopId, x.DealId })
            .HasPrincipalKey(d => new { d.TenantId, d.RooftopId, d.Id });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Stage });
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.DealId });
    }
}
