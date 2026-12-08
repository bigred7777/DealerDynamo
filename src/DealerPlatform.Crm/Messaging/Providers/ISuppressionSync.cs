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
}
