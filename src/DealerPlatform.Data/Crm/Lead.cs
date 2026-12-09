using DealerPlatform.Data.Common;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Lead : RooftopEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public Guid LeadSourceId { get; set; }
    public LeadType Type { get; set; }
    public LeadStatus Status { get; set; }
    public DateTime ReceivedAt { get; set; }
    public Guid? RawPayloadId { get; set; }
    /// <summary>FK to inventory.Vehicle (same tenant).</summary>
    public Guid? VehicleOfInterestId { get; set; }
    public int? DesiredYear { get; set; }
    public string? DesiredMake { get; set; }
    public string? DesiredModel { get; set; }
    public string? TradeInDescription { get; set; }
    public Guid? AssignedUserId { get; set; }
    public Guid? BdcUserId { get; set; }
    public DateTime? FirstResponseAt { get; set; }
    /// <summary>
    /// Final review C2 (ruling R13): for a lead released from Held (the dealer was suspended when it arrived), when it was released (UTC). Its
    /// first-response clock starts here: the SLA job is due at this time plus the SLA, and response-time reporting measures from it.
    /// <see cref="ReceivedAt"/> stays the true arrival. Null for a lead never held.
    /// </summary>
    public DateTime? ReleasedAt { get; set; }
    public Guid? DuplicateOfLeadId { get; set; }
    public bool IsDeleted { get; set; }
}

public class LeadConfiguration : IEntityTypeConfiguration<Lead>
{
    public void Configure(EntityTypeBuilder<Lead> b)
    {
        b.ToTable("Lead", "crm");
        b.Property(x => x.Type).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.FirstResponseAt).HasColumnType("datetime2(3)");
        b.Property(x => x.ReleasedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.TradeInDescription).HasMaxLength(500);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<LeadSource>().WithMany().HasForeignKey(x => x.LeadSourceId);
        b.HasOne<LeadRawPayload>().WithMany().HasForeignKey(x => x.RawPayloadId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.AssignedUserId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.BdcUserId);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.DuplicateOfLeadId);
        b.HasOne<Vehicle>().WithMany().HasForeignKey(x => x.VehicleOfInterestId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.Status, x.ReceivedAt });
    }
}
