using DealerPlatform.Data.Common;
using DealerPlatform.Data.Platform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Crm;

/// <summary>
/// An automatic reply owed to an inbound SMS (Task 12 fix round 1, ruling R36 M2), and the claim of its two-phase send (Plan 4 Task 2):
/// the HELP reply (row inserted with the inbound message) and the opt-out confirmation (row inserted by the <c>crm-system-sms</c> consumer
/// on its first claim, keyed by the OptOut row: <see cref="InboundProviderMessageId"/> = <c>optout:{consentId}</c>). The
/// <c>crm.sms.system_reply</c> event carries only ids (no phone number in the bus). One row per inbound provider message
/// (<c>UX_SystemSmsRequest_Tenant_InboundProviderMessageId</c>), so a provider's resend of the same HELP never replies twice.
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
    /// The provider's id of the inbound message that asked for it (HELP), or <c>optout:{consentId}</c> for an opt-out confirmation (Plan 4
    /// Task 2; renamed from <c>ProviderMessageId</c>, which now holds the outbound id).
    /// </summary>
    public string InboundProviderMessageId { get; set; } = "";

    /// <summary>When the provider accepted the reply (the claim's time when the reaper confirmed it).</summary>
    public DateTime? SentAt { get; set; }

    /// <summary>Plan 4 Task 2: how many times the reply has been claimed for a provider call (0 = never).</summary>
    public int SendAttempt { get; set; }

    /// <summary>Plan 4 Task 2: when the current (or last) claim was made.</summary>
    public DateTime? SendingStartedAt { get; set; }

    /// <summary>Plan 4 Task 2: until when the current claim may record its outcome; cleared when it is settled.</summary>
    public DateTime? SendLeaseUntil { get; set; }

    /// <summary>Plan 4 Task 2: the provider's id of the outbound reply (status callbacks, Task 9).</summary>
    public string? ProviderMessageId { get; set; }

    /// <summary>Plan 4 Task 2: the sender number used by the current claim (for the reaper's lookup).</summary>
    public string? FromAddress { get; set; }

    /// <summary>Plan 4 Task 2: SHA-256 of the UTF-8 text sent by the current claim (for the reaper's lookup).</summary>
    public byte[]? BodyHash { get; set; }

    /// <summary>Plan 4 Task 2: when the reply was given up (refused by the provider, or its outcome stayed unknown).</summary>
    public DateTime? FailedAt { get; set; }

    /// <summary>Plan 4 Task 2: why it was given up: a provider code slug, <c>expired-quiet-hours</c> or <c>send-outcome-unknown</c>.</summary>
    public string? FailureReason { get; set; }
}

public class SystemSmsRequestConfiguration : IEntityTypeConfiguration<SystemSmsRequest>
{
    public void Configure(EntityTypeBuilder<SystemSmsRequest> b)
    {
        b.ToTable("SystemSmsRequest", "crm");
        b.Property(x => x.To).HasMaxLength(32);
        b.Property(x => x.Kind).HasMaxLength(32);
        b.Property(x => x.InboundProviderMessageId).HasMaxLength(200);
        b.Property(x => x.SentAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendingStartedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.SendLeaseUntil).HasColumnType("datetime2(3)");
        b.Property(x => x.ProviderMessageId).HasMaxLength(200);
        b.Property(x => x.FromAddress).HasMaxLength(32);
        b.Property(x => x.BodyHash).HasColumnType("binary(32)");
        b.Property(x => x.FailedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.FailureReason).HasMaxLength(100);
        b.HasOne<Rooftop>().WithMany().HasForeignKey(x => x.RooftopId);
        b.HasIndex(x => new { x.TenantId, x.InboundProviderMessageId }).IsUnique()
            .HasDatabaseName("UX_SystemSmsRequest_Tenant_InboundProviderMessageId");
    }
}
