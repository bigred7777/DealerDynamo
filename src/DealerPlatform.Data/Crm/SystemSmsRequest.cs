using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// An automatic reply owed to an inbound SMS (Task 12 fix round 1, ruling R36 M2), and the claim of its two-phase send (Plan 4 Task 2):
/// the HELP reply (row inserted with the inbound message) and the opt-out confirmation (row inserted by the <c>crm-system-sms</c> consumer
/// on its first claim, keyed by the OptOut row: <see cref="ProviderMessageId"/> = <c>optout:{consentId}</c>). The
/// <c>crm.sms.system_reply</c> event carries only ids (no phone number in the bus). One row per inbound provider message
/// (<c>UX_SystemSmsRequest_Tenant_ProviderMessageId</c>), so a provider's resend of the same HELP never replies twice.
/// <para>
/// States: unclaimed (<see cref="SendingStartedAt"/> null); Sending (<see cref="SendingStartedAt"/> set, <see cref="SentAt"/> and
/// <see cref="FailedAt"/> null: never claimed again, the reaper settles it after <see cref="SendLeaseUntil"/>); Sent (<see cref="SentAt"/>);
/// Failed (<see cref="FailedAt"/>, <see cref="FailureReason"/>). A system text is never resent after an unknown outcome.
/// </para>
/// Grant ReadWrite (the consumer inserts confirmations and updates the claim; rows are never deleted). Personal data (<see cref="To"/>,
/// <see cref="FromAddress"/>): never logged.
/// </summary>
public class SystemSmsRequest : TenantEntity
{
    /// <summary>The rooftop whose crm SMS number replies.</summary>
    public Guid? RooftopId { get; set; }

    /// <summary>E.164 recipient (the inbound sender).</summary>
    public string To { get; set; } = "";

    /// <summary><c>help</c> or <c>optout-confirmation</c> (see <c>SystemSmsKinds</c>).</summary>
    public string Kind { get; set; } = "";

    /// <summary>
    /// The INBOUND key of the row (unique per tenant, <c>UX_SystemSmsRequest_Tenant_ProviderMessageId</c>): for a HELP reply, the provider's id
    /// of the inbound message that asked for it; for a STOP (opt-out) confirmation, <c>optout:{consentId}</c> (Plan 4 Task 2: the
    /// confirmation's row is created on its first claim, so one OptOut gets at most one confirmation; that key never collides with a real
    /// provider id). Not the outbound reply's id: that is <see cref="OutboundProviderMessageId"/> (the column keeps its Plan 3 name for
    /// rolling-deploy safety, ruling R5).
    /// </summary>
    public string ProviderMessageId { get; set; } = "";

    /// <summary>When the provider accepted the reply (the claim's time when the reaper confirmed it).</summary>
    public DateTime? SentAt { get; set; }

    /// <summary>Plan 4 Task 2: how many times the reply has been claimed for a provider call (0 = never).</summary>
    public int SendAttempt { get; set; }

    /// <summary>Plan 4 Task 2: when the current (or last) claim was made.</summary>
    public DateTime? SendingStartedAt { get; set; }

    /// <summary>Plan 4 Task 2: until when the current claim may record its outcome; cleared when it is settled.</summary>
    public DateTime? SendLeaseUntil { get; set; }

    /// <summary>Plan 4 Task 2: the provider's id of the OUTBOUND reply (status callbacks, Task 9); see <see cref="ProviderMessageId"/>.</summary>
    public string? OutboundProviderMessageId { get; set; }

    /// <summary>Plan 4 Task 2: the sender number used by the current claim (for the reaper's lookup).</summary>
    public string? FromAddress { get; set; }

    /// <summary>Plan 4 Task 2: SHA-256 of the UTF-8 text sent by the current claim (for the reaper's lookup).</summary>
    public byte[]? BodyHash { get; set; }

    /// <summary>
    /// Plan 4 Task 6 (fix round 1, I2): the <c>integration.ProviderConnection</c> the current claim sent on, so the reaper looks the send up
    /// on the same connection and adapter; null for the host's Logging provider (<c>ProviderConnectionContext.None</c>). No FK: a lookup
    /// must still work for a Disabled connection, and a missing row only makes the lookup Unknown.
    /// </summary>
    public Guid? ConnectionId { get; set; }

    /// <summary>Plan 4 Task 2: when the reply was given up (refused by the provider, or its outcome stayed unknown).</summary>
    public DateTime? FailedAt { get; set; }

    /// <summary>Plan 4 Task 2: why it was given up: a provider code slug, <c>expired-quiet-hours</c> or <c>send-outcome-unknown</c>.</summary>
    public string? FailureReason { get; set; }

    /// <summary>
    /// Plan 4 Task 9: the provider's error code when a status callback reported the reply failed or undelivered after it was accepted (a
    /// code, never text); null otherwise.
    /// </summary>
    public string? ProviderFailureCode { get; set; }

    /// <summary>
    /// Plan 4 Task 9: a status callback that arrived while the reply was still Sending with no provider id (see
    /// <c>Message.PendingProviderStatus</c>): Sent, Delivered or Failed, applied once the reply is Sent. Cleared when applied.
    /// </summary>
    public DeliveryStatus? PendingProviderStatus { get; set; }

    /// <summary>Plan 4 Task 9: the provider's error code of a pending Failed status.</summary>
    public string? PendingProviderErrorCode { get; set; }

    /// <summary>Plan 4 Task 9: the provider's message id the early callback carried.</summary>
    public string? PendingProviderMessageId { get; set; }
}

public class SystemSmsRequestConfiguration : IEntityTypeConfiguration<SystemSmsRequest>
{
    public void Configure(EntityTypeBuilder<SystemSmsRequest> b)
    {
        b.ToTable("SystemSmsRequest", "crm");
        b.Property(x => x.To).HasMaxLength(32);
        b.Property(x => x.Kind).HasMaxLength(32);
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendingStartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendLeaseUntil).HasColumnType("datetime2(3)");
        b.Property(x => x.OutboundProviderMessageId).HasMaxLength(200);
        b.Property(x => x.FromAddress).HasMaxLength(32);
        b.Property(x => x.BodyHash).HasColumnType("binary(32)");
        b.Property(x => x.FailedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.FailureReason).HasMaxLength(100);
        b.Property(x => x.ProviderFailureCode).HasMaxLength(Message.MaxProviderFailureCodeLength);
        b.Property(x => x.PendingProviderStatus).AsStringEnum();
        b.Property(x => x.PendingProviderErrorCode).HasMaxLength(Message.MaxProviderFailureCodeLength);
        b.Property(x => x.PendingProviderMessageId).HasMaxLength(200);
        b.HasIndex(x => new { x.TenantId, x.OutboundProviderMessageId }).HasFilter("[OutboundProviderMessageId] IS NOT NULL")
            .HasDatabaseName("IX_SystemSmsRequest_Tenant_OutboundProviderMessageId");
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.ProviderMessageId }).IsUnique().HasDatabaseName("UX_SystemSmsRequest_Tenant_ProviderMessageId");
    }
}
