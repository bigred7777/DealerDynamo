using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Data;
using DealerPlatform.Messaging.Scheduling;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Job <see cref="CrmEvents.MessageSendJob"/> (refId = message id): an automated or marketing message that met quiet hours when the
/// <c>crm-messages</c> consumer handled it is sent at the earliest allowed instant. Runs the same <see cref="MessageService.SendQueuedAsync"/>
/// (consent re-checked again; deferred again → rescheduled, which releases this run's claim). The send's claim and outcome commit in
/// transactions of their own (Plan 4 Task 1), independent of <c>SchedulerHost</c>'s transaction, which this handler leaves empty. A Transient
/// provider failure (message Queued again) propagates, so the host retries the job with backoff. Idempotent through the message's status
/// guard. Scoped.
/// </summary>
public sealed class MessageSendJobHandler(MessageService messages) : IScheduledJobHandler
{
    public string Kind => CrmEvents.MessageSendJob;

    public async Task HandleAsync(ScheduledJobContext job, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        await messages.SendQueuedAsync(db, job.RefId, ct);
    }
}
