using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>A two-way SMS or email thread with a customer.</summary>
public class Conversation : TenantEntity, ISoftDeletable
{
    public Guid CustomerId { get; set; }
    public ContactChannel Channel { get; set; }
    public string? Subject { get; set; }
    public Guid? RooftopId { get; set; }
    public DateTime? LastMessageAt { get; set; }
    public bool IsDeleted { get; set; }
}

public class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> b)
    {
        b.ToTable("Conversation", "crm");
        b.Property(x => x.Channel).AsStringEnum();
        b.Property(x => x.Subject).HasMaxLength(200);
        b.Property(x => x.LastMessageAt).HasColumnType("datetime2(3)");
        b.HasOne<Customer>().WithMany().HasForeignKey(x => x.CustomerId);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.LastMessageAt });
        // CRM daily work Task 5: a store's recent conversations ("waiting for a reply", ReplyWaiting.Window), without reading the dealership's.
        b.HasIndex(x => new { x.TenantId, x.RooftopId, x.LastMessageAt }).IncludeProperties(x => new { x.CustomerId, x.Channel });
        // Task 12 (R35): one live thread per (customer, channel, rooftop), so concurrent first messages share it (see Conversations).
        b.HasIndex(x => new { x.TenantId, x.CustomerId, x.Channel, x.RooftopId }).IsUnique()
            .HasFilter("[IsDeleted] = 0 AND [RooftopId] IS NOT NULL").HasDatabaseName("UX_Conversation_Customer_Channel_Rooftop");
    }
}
