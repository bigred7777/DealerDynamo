using DealerPlatform.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace DealerPlatform.Data.Integration;

/// <summary>
/// Pre-tenant routing of provider webhooks (Plan 4 Task 9, spec 7.3/7.4): the SHA-256 of a random 128-bit route key to the tenant and
/// connection it belongs to. The key itself (base64url) is in the callback URLs given to the provider; the send adapter needs it again for
/// each message's status callback URL, so it is also kept envelope-encrypted under the tenant's data key (<see cref="KeyCiphertext"/>, purpose
/// <c>integration.ProviderWebhookRoute.Key</c>, row id <see cref="Id"/>), never in plain text. Outside RLS (listed in
/// <c>security.RlsExclusion</c>) and ProcOnly, like <see cref="InboundRoute"/>: written only by <c>integration.usp_CreateProviderWebhookRoute</c>
/// (as the tenant in SESSION_CONTEXT, for one of its connections) and read only by <c>integration.usp_ResolveProviderWebhook</c> (no tenant).
/// A connection has at most one active key (<see cref="RetiredAt"/> null); creating another retires the previous one, which still resolves
/// for a grace period (7 days by default: late delivery receipts). Mapped so the migration creates it; the application never touches it directly.
/// </summary>
public class ProviderWebhookRoute
{
    /// <summary>The row's id: the encryption's row binding.</summary>
    public Guid Id { get; set; }

    /// <summary>SHA-256 of the route key's UTF-8 text (binary(32)); the key itself is never stored.</summary>
    public byte[] RouteKeyHash { get; set; } = [];

    public Guid TenantId { get; set; }

    public Guid ConnectionId { get; set; }

    public ProviderKind Provider { get; set; }

    /// <summary>The route key, encrypted under the tenant's data key (AES-GCM), bound to <see cref="Id"/>.</summary>
    public byte[] KeyCiphertext { get; set; } = [];

    public string EncryptionKeyId { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>When a newer key replaced this one (it resolves for the grace period more); null while it is the connection's active key.</summary>
    public DateTime? RetiredAt { get; set; }
}

public class ProviderWebhookRouteConfiguration : IEntityTypeConfiguration<ProviderWebhookRoute>
{
    public void Configure(EntityTypeBuilder<ProviderWebhookRoute> b)
    {
        b.ToTable("ProviderWebhookRoute", "integration");
        b.HasKey(x => x.RouteKeyHash);
        b.Property(x => x.RouteKeyHash).HasColumnType("binary(32)");
        b.Property(x => x.Provider).AsStringEnum();
        b.Property(x => x.KeyCiphertext).HasColumnType("varbinary(max)");
        b.Property(x => x.EncryptionKeyId).HasMaxLength(100);
        b.HasIndex(x => x.Id).IsUnique();
        b.Property(x => x.CreatedAt).HasColumnType("datetime2(3)");
        b.Property(x => x.RetiredAt).HasColumnType("datetime2(3)");
        // At most one active key per connection (also the create procedure's lookup).
        b.HasIndex(x => new { x.TenantId, x.ConnectionId }).IsUnique().HasFilter("[RetiredAt] IS NULL")
            .HasDatabaseName("UX_ProviderWebhookRoute_Active");
    }
}

/// <summary>
/// One provider callback already processed (Plan 4 Task 9, spec 7.4): the dedupe key of a webhook event, unique per tenant, provider and
/// <see cref="EventId"/> (Twilio: <c>MessageSid:MessageStatus</c> for a status callback, the inbound <c>MessageSid</c> for an inbound
/// text; SendGrid's <c>sg_event_id</c> later). Inserted in the same transaction as the event's effects, so a redelivered callback does
/// nothing. Under RLS; grant ReadInsert (written once, never changed). Holds ids only.
/// </summary>
public class ProviderEventReceipt : TenantEntity
{
    public const int MaxEventIdLength = 200;

    public ProviderKind Provider { get; set; }

    public string EventId { get; set; } = "";

    public DateTime ReceivedAt { get; set; }
}

public class ProviderEventReceiptConfiguration : IEntityTypeConfiguration<ProviderEventReceipt>
{
    public void Configure(EntityTypeBuilder<ProviderEventReceipt> b)
    {
        b.ToTable("ProviderEventReceipt", "integration");
        b.Property(x => x.Provider).AsStringEnum();
        b.Property(x => x.EventId).HasMaxLength(ProviderEventReceipt.MaxEventIdLength);
        b.Property(x => x.ReceivedAt).HasColumnType("datetime2(3)");
        b.HasIndex(x => new { x.TenantId, x.Provider, x.EventId }).IsUnique().HasDatabaseName("UX_ProviderEventReceipt_Event");
    }
}
