using System.Text.Json;
using System.Text.Json.Serialization;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Tenancy;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DealerPlatform.Crm.Handlers;

/// <summary>
/// Consumer <c>crm-leads</c> (queue <c>dp.crm-leads</c>): runs <see cref="LeadProcessor.ProcessAsync"/> for every
/// <c>crm.lead.received</c>.
/// <para>
/// <b>Transaction.</b> <c>ConsumerHost</c> opens the message's transaction (inbox row + handler + save) before calling this handler, so
/// processing joins it (<see cref="LeadTransaction"/>, ambient case) and does not retry deadlocks itself: a deadlock victim's rollback
/// already took the inbox row with it, and only the host can start over. The 1205 propagates; <c>ConsumerHost.IsTransient</c> lists 1205,
/// so the message goes to the first retry queue without consuming a retry (and is parked only after <c>MaxTransientAge</c>). A
/// redelivery after a crash is absorbed by the inbox, and a second <c>crm.lead.received</c> for the same raw payload by the
/// processor's <c>Processed</c> check.
/// </para>
/// <para>
/// <b>Account status (Plan 5 Task 4).</b> First, the tenant's status is read with a shared lock held until commit
/// (<see cref="LeadIntake.TenantStatusLockedAsync"/>). A tenant that is not active (a lead accepted just before a suspension, or
/// re-enqueued by the reconciler meanwhile) is not processed: while Suspended the raw row moves <c>Received</c> → <c>Held</c> (guarded, so a
/// <c>Processed</c> or already held row is left alone) for <see cref="HeldLeadReleaseJobHandler"/>; while Closed (final review C7) it moves
/// <c>Received</c> → <c>Rejected</c> with <see cref="TenantClosedReason"/>, so a Closed dealer never gains Held rows. Then the message completes.
/// </para>
/// <para>
/// <b>Held inbound messages (Plan 5 Task 5).</b> An active tenant's lead whose raw payload is an inbound message (an unknown sender's
/// text or email held while the dealer was suspended, now released) goes to <see cref="InboundMessageService.ProcessReleasedAsync"/>,
/// which processes the lead and attaches the customer's message exactly once; every other lead goes to the processor as before.
/// </para>
/// Accepts enum values as names or numbers (the outbox writes numbers; another producer may write names). An unknown payload version
/// throws (retried, then parked for an operator). Stateless (singleton).
/// </summary>
public sealed class LeadReceivedHandler(
    LeadProcessor processor, InboundMessageService inbound, ILogger<LeadReceivedHandler>? logger = null, TimeProvider? time = null)
    : IIntegrationEventHandler
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ILogger _logger = logger ?? NullLogger<LeadReceivedHandler>.Instance;

    private static readonly JsonSerializerOptions Json = new(IntegrationEvent.JsonOptions) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>Final review C7: the reject reason of a lead in flight when its dealer was Closed.</summary>
    public const string TenantClosedReason = "tenant-closed";

    public string Name => "crm-leads";

    public IReadOnlyList<string> Bindings { get; } = ["crm:" + LeadReceived.RoutingKey];

    public async Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(e);
        var lead = e.Payload.Deserialize<LeadReceived>(Json) ?? throw new InvalidOperationException("crm.lead.received without a payload.");
        if (lead.Version != LeadReceived.CurrentVersion)
            throw new NotSupportedException($"crm.lead.received payload version {lead.Version} is not supported.");
        ArgumentNullException.ThrowIfNull(db);
        var tenantId = db.Tenant.TenantId ?? throw new InvalidOperationException("crm.lead.received needs a tenant context.");

        var status = await LeadIntake.TenantStatusLockedAsync(db, tenantId, ct);
        if (status == DealerPlatform.Data.Platform.TenantStatus.Closed)
        {
            // Final review C7: a Closed dealer's leads are refused, never held (a Closed dealer never gains Held rows: nothing would release
            // them). The in-flight row ends Rejected with a fixed reason, as intake would have refused it.
            var received = LeadRawPayloadStatus.Received;
            var actor = db.Tenant.UserId;
            var now = _time.GetUtcNow().UtcDateTime;
            var rejected = await db.Set<LeadRawPayload>().Where(r => r.Id == lead.RawPayloadId && r.ProcessingStatus == received)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Rejected)
                    .SetProperty(r => r.RejectReason, TenantClosedReason)
                    .SetProperty(r => r.UpdatedAt, now)
                    .SetProperty(r => r.UpdatedBy, actor), ct);
            _logger.LogInformation("Raw lead payload {RawPayloadId} of tenant {TenantId} not processed: the tenant is {Status} ({Outcome}).",
                lead.RawPayloadId, tenantId, status, rejected == 1 ? "refused" : "nothing to refuse");
            return;
        }
        if (!TenantAvailability.IsActive(status))
        {
            var received = LeadRawPayloadStatus.Received;
            var actor = db.Tenant.UserId;
            var now = _time.GetUtcNow().UtcDateTime;
            var held = await db.Set<LeadRawPayload>().Where(r => r.Id == lead.RawPayloadId && r.ProcessingStatus == received)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Held)
                    .SetProperty(r => r.UpdatedAt, now)
                    .SetProperty(r => r.UpdatedBy, actor), ct);
            _logger.LogInformation("Raw lead payload {RawPayloadId} of tenant {TenantId} not processed: the tenant is {Status} ({Held}).",
                lead.RawPayloadId, tenantId, status, held == 1 ? "held" : "nothing to hold");
            return;
        }

        // Plan 5 Task 5: a released inbound message's lead is processed by the inbound service, which also attaches the message.
        if (await inbound.ProcessReleasedAsync(db, lead, ct))
            return;
        await processor.ProcessAsync(db, lead, ct);
    }
}
