using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Processes;

/// <summary>
/// The Task 12 stop hook, implemented (Task 13): stops the sales processes of every lead of the customer that has an Active or Paused
/// enrollment, through <see cref="EnrollmentService.StopAsync"/> (with the caller's <c>autoOnly</c>; inbound messaging always passes true:
/// Active enrollments are Paused, tasks stay open; R40). Runs on the caller's context and transaction; leads are visited in id order so two concurrent stops for one customer lock
/// enrollments in the same order. Stateless.
/// </summary>
public sealed class ProcessEnrollmentStopper(EnrollmentService enrollments) : IEnrollmentStopper
{
    public async Task StopForCustomerAsync(PlatformDbContext db, Guid customerId, string reason, bool autoOnly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var leads = db.Set<Lead>().Where(l => l.CustomerId == customerId).Select(l => (Guid?)l.Id);
        var leadIds = await db.Set<ProcessEnrollment>()
            .Where(e => (e.Status == EnrollmentStatus.Active || e.Status == EnrollmentStatus.Paused) && leads.Contains(e.LeadId))
            .Select(e => e.LeadId!.Value).Distinct().OrderBy(id => id).ToListAsync(ct);
        foreach (var leadId in leadIds)
            await enrollments.StopAsync(db, leadId, reason, autoOnly, ct);
    }
}
