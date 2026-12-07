using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace DealerPlatform.Crm.Campaigns;

/// <summary>What an unsubscribe link did. The public page is the same for all three (it never reveals whether the row exists).</summary>
public enum UnsubscribeOutcome { OptedOut, AlreadyOptedOut, NotFound }

/// <summary>
/// The work behind an unsubscribe link (Plan 3 Task 16), on a context opened as the token's tenant. Stateless (singleton). Writes only
/// <c>crm.*</c>. Logs ids only.
/// <list type="bullet">
/// <item>The <see cref="CustomerEmail"/> row is read even when soft-deleted (an unsubscribe is honoured for an address someone removed);
/// a row that no longer exists (or belongs to another tenant) is <see cref="UnsubscribeOutcome.NotFound"/> and nothing is written.</item>
/// <item>Under the address's consent lock (<see cref="RevocationService.LockPointAsync"/>): when the latest consent for the address is already
/// an opt-out, nothing more (idempotent). Otherwise an append-only <c>OptOut</c> row (<see cref="Source"/>, basis InboundInitiated, evidence
/// <c>customer-email:{id}</c>, credited to the email row's own customer, also when others share the address) as <see cref="InboundMessageService"/> writes
/// an email keyword opt-out, any open possible revocation for the address is confirmed, automated sales-process steps stop and a system note
/// goes on the customer's timeline.</item>
/// </list>
/// </summary>
public sealed partial class UnsubscribeService(
    CustomerService customers, RevocationService revocations, IEnrollmentStopper stopper, TimeProvider time, ILogger<UnsubscribeService> logger)
{
    /// <summary><see cref="ContactConsent.Source"/> of an opt-out written by an unsubscribe link.</summary>
    public const string Source = "unsubscribe-link";

    public async Task<UnsubscribeOutcome> OptOutAsync(PlatformDbContext db, Guid customerEmailId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("An unsubscribe needs a tenant context.");
        var outcome = await LeadTransaction.RunAsync(db, async token =>
        {
            var row = await db.Set<CustomerEmail>().IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.Id == customerEmailId && e.TenantId == tenantId)
                .Select(e => new { e.Address, e.CustomerId }).SingleOrDefaultAsync(token);
            if (row is null)
                return UnsubscribeOutcome.NotFound;
            var point = ContactPoints.NormalizeEmail(row.Address) ?? row.Address;
            await RevocationService.LockPointAsync(db, ContactChannel.Email, point, token);
            var latest = await ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().Where(c => c.Channel == ContactChannel.Email && c.ContactPoint == point))
                .AsNoTracking().FirstOrDefaultAsync(token);
            if (latest is { Status: ConsentStatus.OptOut })
                return UnsubscribeOutcome.AlreadyOptedOut;

            var now = time.GetUtcNow().UtcDateTime;
            // Fix round 1 (M3): the link was issued for this row, so its customer is the one who asked, even when others share the
            // address (CustomerMatcher would give none for a shared address).
            var customerId = row.CustomerId;
            customers.RecordPointConsent(db, customerId, ContactChannel.Email, point, ConsentStatus.OptOut, ConsentBasis.InboundInitiated, Source,
                $"customer-email:{customerEmailId}", ConsentCapturedBy.Dealer);
            await revocations.CloseOpenAsync(db, ContactChannel.Email, point, PossibleRevocationStatus.Confirmed, null, null, now, token);
            {
                await stopper.StopForCustomerAsync(db, customerId, EnrollmentStopReasons.OptedOut, autoOnly: true, token);
                db.Add(new Activity
                {
                    // A system note (no Direction): never counted as contact.
                    TenantId = tenantId, CustomerId = customerId, Kind = ActivityKind.Note, Direction = null, Outcome = InboundMessageService.OptOutNoteOutcome,
                    Body = $"The customer opted out of Email ({Source}).", OccurredAt = now,
                });
            }

            return UnsubscribeOutcome.OptedOut;
        }, ct);
        LogOutcome(logger, customerEmailId, outcome);
        return outcome;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Unsubscribe link for email row {CustomerEmailId}: {Outcome}.")]
    private static partial void LogOutcome(ILogger logger, Guid customerEmailId, UnsubscribeOutcome outcome);
}
