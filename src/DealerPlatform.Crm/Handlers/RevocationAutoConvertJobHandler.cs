using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.RevocationAutoConvertJob"/> (refId = <c>crm.PossibleRevocation</c> id), due two business days after a Tier 3
/// flag (R35; holiday-aware, R37), rescheduled when phrase evidence upgrades an Open flag (NI1). What it does to a flag that is still Open
/// (<see cref="RevocationService.AutoConvertAsync"/>):
/// <list type="bullet">
/// <item><b>Convert</b>: a <c>Phrase</c> flag (a revocation phrase in a long message, or a demoted one) becomes an OptOut and the record
/// AutoConverted.</item>
/// <item><b>Escalate</b> (U6): any other flag (a single word, wrong number, who is this) is never turned into an opt-out by time. It gets
/// <c>EscalatedAt</c> and <c>crm.revocation.escalated</c> is sent to managers once; it stays Open, so automated and marketing sends stay
/// paused until staff resolve it.</item>
/// </list>
/// Anything else (gone, resolved, already escalated) → nothing. Idempotent (point lock, then the record under UPDLOCK). Logs the outcome
/// with ids only. Runs inside <c>SchedulerHost</c>'s transaction (which saves and commits). Stateless.
/// </summary>
public sealed partial class RevocationAutoConvertJobHandler(RevocationService revocations, ILogger<RevocationAutoConvertJobHandler> logger)
    : IScheduledJobHandler
{
    public string Kind => CrmEvents.RevocationAutoConvertJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var outcome = await revocations.AutoConvertAsync(db, job.RefId, ct);
        LogOutcome(logger, job.RefId, job.TenantId, outcome);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Possible revocation job for {RevocationId} (tenant {TenantId}): {Outcome}.")]
    private static partial void LogOutcome(ILogger logger, Guid revocationId, Guid tenantId, AutoConvertOutcome outcome);
}
