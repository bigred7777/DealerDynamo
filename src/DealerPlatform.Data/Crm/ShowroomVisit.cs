using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class ShowroomVisit : RooftopEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public Guid? OpportunityId { get; set; }
    public DateTime ArrivedAt { get; set; }
    public DateTime? DepartedAt { get; set; }
    public Guid? SalespersonId { get; set; }
    public UpType UpType { get; set; }
    public string? Outcome { get; set; }
    public bool IsDeleted { get; set; }

    /// <summary>
    /// The key the client made for this walk-in and sends again with every retry, so that a walk-in sent twice is one visit. Null: none was sent.
    /// </summary>
    public Guid? ClientKey { get; set; }
}

public class ShowroomVisitConfiguration : IEntityTypeConfiguration<ShowroomVisit>
{
    public void Configure(EntityTypeBuilder<ShowroomVisit> b)
    {
        b.ToTable("ShowroomVisit", "crm", t =>
            t.HasCheckConstraint("CK_ShowroomVisit_Times", "[DepartedAt] IS NULL OR [DepartedAt] >= [ArrivedAt]"));
        b.Property(x => x.UpType).AsStringEnum();
        b.Property(x => x.Outcome).HasMaxLength(200);
        b.Property(x => x.ArrivedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.DepartedAt).HasColumnType("datetime2(3)");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Opportunity>().WithMany().HasForeignKey(x => x.OpportunityId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.SalespersonId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ArrivedAt });
        // CRM showroom Task 2: "in the showroom now" (a store's open visits, newest first) seeks this small filtered index instead of reading
        // every visit the store ever logged. Required: ShowroomService.OpenVisitsAt names it in a hint, with this filter written out, so the
        // query fails when the index is missing or its filter changes.
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.ArrivedAt }, "IX_ShowroomVisit_Open").HasFilter("[DepartedAt] IS NULL AND [IsDeleted] = 0");
        // CRM return visits Task 1: a retry key is used once in a dealership. A deleted visit keeps its key.
        b.HasIndex(x => new { x.TenantId, x.ClientKey }, "IX_ShowroomVisit_ClientKey").IsUnique().HasFilter("[ClientKey] IS NOT NULL");
    }
}
