using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Messaging.Scheduling;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.RevocationAutoConvertJob"/> (refId = <c>crm.PossibleRevocation</c> id), scheduled two business days after a
/// Tier 3 flag (R35). Still Open when it runs → an OptOut and status AutoConverted (<see cref="RevocationService.AutoConvertAsync"/>);
/// otherwise nothing. Idempotent (the record is locked and its status checked). Runs inside <c>SchedulerHost</c>'s transaction (which
/// saves and commits). Stateless.
/// </summary>
public sealed class RevocationAutoConvertJobHandler(RevocationService revocations) : IScheduledJobHandler
{
    public string Kind => CrmEvents.RevocationAutoConvertJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        await revocations.AutoConvertAsync(db, job.RefId, ct);
    }
}
