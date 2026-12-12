using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Chat;

/// <summary>
/// One chat message. <see cref="Seq"/> is gap-free and strictly increasing within its thread (<c>UX_Message_Thread_Seq</c>). A user's
/// message names <see cref="SenderUserId"/>; a staff message names <see cref="StaffSubject"/> instead (<c>CK_Message_Sender</c>).
/// <see cref="ClientMessageId"/> makes a resend idempotent per sender (<c>UX_Message_ClientMessage</c>). Never edited or deleted:
/// manifest ReadInsert. Not audited, and its text is never logged.
/// </summary>
public class ChatMessage : TenantEntity
{
    public const int MaxBodyLength = 4000;
    public const int MaxStaffSubjectLength = 200;

    public Guid ThreadId { get; set; }
    public long Seq { get; set; }
    public ChatSenderKind SenderKind { get; set; }
    public Guid? SenderUserId { get; set; }
    public string? StaffSubject { get; set; }
    public string Body { get; set; } = "";
    public DateTime SentAt { get; set; }
    public Guid ClientMessageId { get; set; }
}

public class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatMessage> b)
    {
        b.ToTable("Message", "chat", t =>
        {
            t.HasCheckConstraint("CK_Message_Sender",
                "([SenderKind] = N'User' AND [SenderUserId] IS NOT NULL AND [StaffSubject] IS NULL)"
                + " OR ([SenderKind] = N'Staff' AND [SenderUserId] IS NULL AND [StaffSubject] IS NOT NULL)");
            t.HasCheckConstraint("CK_Message_Body", "LEN([Body]) >= 1");
        });
        b.Property(x => x.SenderKind).AsStringEnum();
        b.Property(x => x.StaffSubject).HasMaxLength(ChatMessage.MaxStaffSubjectLength);
        b.Property(x => x.Body).HasMaxLength(ChatMessage.MaxBodyLength);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.HasOne<ChatThread>().WithMany().HasForeignKey(x => x.ThreadId);
        b.HasOne<User>().WithMany().HasForeignKey(x => x.SenderUserId);
        b.HasIndex(x => new { x.TenantId, x.ThreadId, x.Seq }, "UX_Message_Thread_Seq").IsUnique();
        // No filter: EF would add "IS NOT NULL" for both nullable sender columns, which CK_Message_Sender makes always false, so the
        // index would cover no row. Unfiltered, SQL Server treats the null sender column as equal, which is the dedupe we want.
        b.HasIndex(x => new { x.TenantId, x.ThreadId, x.SenderKind, x.SenderUserId, x.StaffSubject, x.ClientMessageId }, "UX_Message_ClientMessage")
            .IsUnique().HasFilter(null);
    }
}
