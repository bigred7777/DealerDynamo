using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Message : TenantEntity, ISoftDeletable
{
    public Guid ConversationId { get; set; }
    public Direction Direction { get; set; }
    public string? FromAddress { get; set; }
    public string? ToAddress { get; set; }
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    /// <summary>The provider's own id for this message (Twilio SID, email Message-ID), for status callbacks.</summary>
    public string? ProviderMessageId { get; set; }
    public DeliveryStatus DeliveryStatus { get; set; }
    public DateTime SentAt { get; set; }
    /// <summary>Outbound only (Task 11): the purpose the consent policy checks at queue and again at send time. Null for inbound.</summary>
    public MessagePurpose? Purpose { get; set; }
    /// <summary>
    /// Outbound only (Task 11 fix round 1): the lead this message answers, when the sender named one. A sent Conversational or
    /// Transactional message records that lead's first response (and no other). Composite tenant FK to crm.Lead.
    /// </summary>
    public Guid? LeadId { get; set; }
    /// <summary>
    /// Outbound only (Task 15 fix round 1): whether sending this message records a first response on the customer's leads (Conversational
    /// and Transactional purposes only). False for automated transactional texts such as appointment reminders. Default 1 in the database.
    /// </summary>
    public bool CountsAsResponse { get; set; } = true;
    /// <summary>
    /// Outbound marketing email only (Task 16): the one-click unsubscribe URL sent as the <c>List-Unsubscribe</c> header (RFC 8058). It
    /// carries a token: never logged.
    /// </summary>
    public string? ListUnsubscribeUrl { get; set; }
    public bool IsDeleted { get; set; }
}

public class MessageConfiguration : IEntityTypeConfiguration<Message>
{
    public void Configure(EntityTypeBuilder<Message> b)
    {
        b.ToTable("Message", "crm");
        b.Property(x => x.Direction).AsStringEnum();
        b.Property(x => x.DeliveryStatus).AsStringEnum();
        b.Property(x => x.Purpose).AsStringEnum();
        b.Property(x => x.FromAddress).HasMaxLength(320);
        b.Property(x => x.ToAddress).HasMaxLength(320);
        b.Property(x => x.Subject).HasMaxLength(200);
        b.Property(x => x.Body).HasColumnType("nvarchar(max)");
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.ListUnsubscribeUrl).HasMaxLength(500);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        // Default 1 for existing rows; the sentinel is true so EF sends an explicit false and lets the default supply true.
        b.Property(x => x.CountsAsResponse).HasDefaultValue(true).HasSentinel(true);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.TenantId, x.ProviderMessageId }).HasFilter("[ProviderMessageId] IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.ConversationId, x.SentAt });
    }
}
