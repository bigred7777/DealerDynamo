namespace DealerPlatform.Crm.Messaging.Providers;

/// <summary>
/// Keeps the email provider's suppression lists in step with CRM consent (Plan 4 Task 11, spec 7.4). Called after commit, through the outbox
/// (<c>crm.email.suppression_sync</c>, consumer <c>crm-email-suppression</c>), so a provider failure never rolls back the consent: the
/// consumer host retries the event instead. Singleton.
/// </summary>
public interface ISuppressionSync
{
    /// <summary>
    /// A Written email opt-in was recorded for <paramref name="emailAddress"/> in <paramref name="tenantId"/>: remove the address from the
    /// provider's unsubscribe and bounce suppressions for the tenant's active email connections. Never from spam reports (that address stays
    /// dropped). Idempotent. Throws when the provider could not be reached or refused (the caller retries).
    /// </summary>
    Task OnOptInAsync(Guid tenantId, string emailAddress, CancellationToken ct);

    /// <summary>
    /// User decision 5 (review fix round 1, I2): staff cleared <paramref name="emailAddress"/>'s undeliverable flag in
    /// <paramref name="tenantId"/>: remove the address from the provider's <b>bounce</b> suppression only, for the tenant's active email
    /// connections. Never from unsubscribes or spam reports. Does nothing when the tenant has no such connection. Idempotent (not on the list
    /// counts as done). Throws when the provider could not be reached or refused (the caller retries).
    /// </summary>
    Task OnBounceClearedAsync(Guid tenantId, string emailAddress, CancellationToken ct);
}
