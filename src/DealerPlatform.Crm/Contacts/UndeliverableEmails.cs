using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>
/// User decision 5 (spec 7.4, the <c>bounce</c> row): the undeliverable flag on the customer's email contact points
/// (<see cref="CustomerEmail.UndeliverableAt"/>, <see cref="CustomerEmail.UndeliverableReason"/>).
/// <list type="bullet">
/// <item><b>Set</b> by a provider hard bounce (<see cref="FlagAsync"/>, from <c>DeliveryCallbackService.ApplyEmailAsync</c>) on every live
/// point of the tenant (RLS) with the message's normalised To address, so several customers sharing it are all flagged.</item>
/// <item><b>Effect:</b> an email to the conversation customer's flagged point is denied at queue and failed at claim (before any provider
/// call) with <see cref="SendDeniedReason"/>, whatever its purpose: SendGrid would drop it anyway. Checked after consent's denial and before
/// its quiet-hours deferral.</item>
/// <item><b>Cleared</b> when the point's address changes (<see cref="CustomerEmail.Address"/>), when staff clear it
/// (<c>DELETE /api/customers/{id}/emails/{emailId}/undeliverable</c>: every point of the tenant with the address, audited
/// <see cref="ClearedAuditAction"/> per point, and SendGrid's bounce suppression lifted after commit), and by a dealer Written
/// email opt-in for the address (<see cref="ClearForAddressAsync"/>, in the consent's transaction: the same opt-in lifts SendGrid's bounce
/// suppression).</item>
/// </list>
/// Set-based updates (no tracked rows), so a concurrent edit of the customer never fails the webhook or the consent write. Nothing here
/// logs: callers log ids and reason codes only, never the address.
/// </summary>
public static class UndeliverableEmails
{
    /// <summary>The <see cref="CustomerEmail.UndeliverableReason"/> a hard bounce records.</summary>
    public const string HardBounceReason = "hard-bounce";

    /// <summary>The failure reason of an email to an undeliverable point (queue-time denial and claim-time failure).</summary>
    public const string SendDeniedReason = "email-undeliverable";

    /// <summary>The <c>platform.AuditLog.Action</c> when staff clear the flag.</summary>
    public const string ClearedAuditAction = "Email:UndeliverableCleared";

    /// <summary>
    /// Flags the tenant's live email points with <paramref name="address"/> (normalised here as consent points are) that are not flagged yet,
    /// with <paramref name="reason"/> at <paramref name="at"/>; an already flagged point keeps its first time. Returns how many were flagged.
    /// </summary>
    public static async Task<int> FlagAsync(PlatformDbContext db, string? address, string reason, DateTime at, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (reason.Length > CustomerEmail.MaxUndeliverableReasonLength)
            throw new ArgumentOutOfRangeException(nameof(reason), "A reason code is at most 64 characters.");
        if (ContactPoints.NormalizeEmail(address ?? "") is not { } point)
            return 0;
        var user = db.Tenant.UserId;
        return await db.Set<CustomerEmail>().Where(e => e.Address == point && e.UndeliverableAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.UndeliverableAt, at).SetProperty(e => e.UndeliverableReason, reason)
                .SetProperty(e => e.UpdatedAt, now).SetProperty(e => e.UpdatedBy, user), ct);
    }

    /// <summary>Clears the flag on every live email point of the tenant with the already normalised <paramref name="point"/>; returns how many.</summary>
    public static async Task<int> ClearForAddressAsync(PlatformDbContext db, string point, DateTime now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(point);
        var user = db.Tenant.UserId;
        return await db.Set<CustomerEmail>().Where(e => e.Address == point && e.UndeliverableAt != null)
            .ExecuteUpdateAsync(u => u.SetProperty(e => e.UndeliverableAt, (DateTime?)null).SetProperty(e => e.UndeliverableReason, (string?)null)
                .SetProperty(e => e.UpdatedAt, now).SetProperty(e => e.UpdatedBy, user), ct);
    }

    /// <summary>Whether <paramref name="customerId"/>'s live email point with <paramref name="address"/> (normalised here) is flagged.</summary>
    public static Task<bool> IsFlaggedAsync(PlatformDbContext db, Guid customerId, string? address, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        if (ContactPoints.NormalizeEmail(address ?? "") is not { } point)
            return Task.FromResult(false);
        return db.Set<CustomerEmail>().AnyAsync(e => e.CustomerId == customerId && e.Address == point && e.UndeliverableAt != null, ct);
    }
}
