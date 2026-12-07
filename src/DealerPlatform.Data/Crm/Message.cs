using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

public class Message : TenantEntity, ISoftDeletable
{
    public const int MaxProviderFailureCodeLength = 100;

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
    /// <summary>
    /// Outbound only (Plan 4 Task 1): how many times the message has been claimed for a provider call (0 = never). An outcome is recorded
    /// only for the attempt that is still current, so a late outcome of an earlier attempt changes nothing.
    /// </summary>
    public int SendAttempt { get; set; }
    /// <summary>Outbound only (Plan 4 Task 1): when the current (or last) claim moved the message to <see cref="DeliveryStatus.Sending"/>.</summary>
    public DateTime? SendingStartedAt { get; set; }
    /// <summary>
    /// Outbound only (Plan 4 Task 1): until when the current claim may still record its outcome; a message still Sending after this has an
    /// unknown outcome (the reaper's business). Cleared when the outcome is recorded.
    /// </summary>
    public DateTime? SendLeaseUntil { get; set; }
    /// <summary>Outbound only (Plan 4 Task 1): SHA-256 of the UTF-8 body, set at claim (the reaper matches a provider's message list on it).</summary>
    public byte[]? BodyHash { get; set; }
    /// <summary>
    /// Plan 4 Task 6 (fix round 1, I2): the <c>integration.ProviderConnection</c> the current claim sent on, so the reaper looks the send up
    /// on the same connection and adapter; null for the host's Logging provider (<c>ProviderConnectionContext.None</c>). No FK: a lookup
    /// must still work for a Disabled connection, and a missing row only makes the lookup Unknown.
    /// </summary>
    public Guid? ConnectionId { get; set; }
    /// <summary>
    /// Plan 4 Task 8 (ruling R12): for an <c>Automated</c> or <c>Marketing</c> SMS, the <c>CapturedBy</c> of the consent that qualified the
    /// send at its claim; null for every other message. The third-party consent kill switch counts the sends that relied on
    /// <see cref="ConsentCapturedBy.ThirdPartyLead"/>.
    /// </summary>
    public ConsentCapturedBy? ConsentCapturedBy { get; set; }
    /// <summary>
    /// Plan 4 Task 8: the provider's failure code of a send the provider refused or reported failed (a code slug such as Twilio's
    /// <c>30007</c>, never message text); null otherwise. The kill switch counts carrier complaints from it.
    /// </summary>
    public string? ProviderFailureCode { get; set; }
    /// <summary>
    /// Plan 4 Task 9: a provider status callback that arrived while the message was still <see cref="DeliveryStatus.Sending"/> with no
    /// provider id (before the send's outcome was recorded): the status it reported (<see cref="DeliveryStatus.Sent"/>,
    /// <see cref="DeliveryStatus.Delivered"/> or <see cref="DeliveryStatus.Failed"/>), applied once the message is Sent (by the outcome, or by
    /// the reaper, which settles the send with <see cref="PendingProviderMessageId"/>). Cleared when applied.
    /// </summary>
    public DeliveryStatus? PendingProviderStatus { get; set; }
    /// <summary>Plan 4 Task 9: the provider's error code of a <see cref="PendingProviderStatus"/> of Failed (a code, never text).</summary>
    public string? PendingProviderErrorCode { get; set; }
    /// <summary>Plan 4 Task 9: the provider's message id the early callback carried (proof the provider accepted the send).</summary>
    public string? PendingProviderMessageId { get; set; }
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
        b.Property(x => x.ConsentCapturedBy).AsStringEnum();
        b.Property(x => x.ProviderFailureCode).HasMaxLength(Message.MaxProviderFailureCodeLength);
        b.Property(x => x.PendingProviderStatus).AsStringEnum();
        b.Property(x => x.PendingProviderErrorCode).HasMaxLength(Message.MaxProviderFailureCodeLength);
        b.Property(x => x.PendingProviderMessageId).HasMaxLength(200);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendingStartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendLeaseUntil).HasColumnType("datetime2(3)");
        b.Property(x => x.BodyHash).HasColumnType("binary(32)");
        // Default 1 for existing rows; the sentinel is true so EF sends an explicit false and lets the default supply true.
        b.Property(x => x.CountsAsResponse).HasDefaultValue(true).HasSentinel(true);
        b.HasOne<Lead>().WithMany().HasForeignKey(x => x.LeadId);
        b.HasOne<Conversation>().WithMany().HasForeignKey(x => x.ConversationId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => new { x.TenantId, x.ProviderMessageId }).HasFilter("[ProviderMessageId] IS NOT NULL");
        b.HasIndex(x => new { x.TenantId, x.ConversationId, x.SentAt });
    }
}
