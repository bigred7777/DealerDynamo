using DealerPlatform.Data.Common;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Parts;

/// <summary>Counter or wholesale sale. No customer means a walk-in cash sale.</summary>
public class PartsTicket : RooftopEntity
{
    public string TicketNumber { get; set; } = "";
    public Guid? CustomerId { get; set; }
    public Guid? ClerkUserId { get; set; }
    public PartsTicketKind Kind { get; set; }
    public PartsTicketStatus Status { get; set; }
    public DateTime? SoldAt { get; set; }
    public decimal Subtotal { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal Total { get; set; }
}

public class PartsTicketConfiguration : IEntityTypeConfiguration<PartsTicket>
{
    public void Configure(EntityTypeBuilder<PartsTicket> b)
    {
        b.ToTable("PartsTicket", "parts");
        b.Property(x => x.TicketNumber).HasMaxLength(40);
        b.Property(x => x.Kind).AsStringEnum();
        b.Property(x => x.Status).AsStringEnum();
        b.Property(x => x.SoldAt).HasColumnType("datetime2(3)");
        b.AllowsRooftopChildren();
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.ClerkUserId);
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.TicketNumber }).IsUnique();
        b.HasIndex(x => new { x.TenantId, x.CustomerId });
    }
}
