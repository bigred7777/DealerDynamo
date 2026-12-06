using System.Text.Json;
using DealerPlatform.Crm.Contracts;
using DealerPlatform.Crm.Handlers;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Messaging.Scheduling;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace DealerPlatform.Crm.Pipeline;

public enum ReprocessOutcome { Accepted, NotFound, NotRejected, StillRejected }

/// <param name="Reason">The fixed reason code when <see cref="ReprocessOutcome.StillRejected"/>.</param>
public sealed record ReprocessResult(ReprocessOutcome Outcome, string? Reason = null);

/// <summary>
/// Re-parses a stored <c>Rejected</c> raw lead payload with the CURRENT parsers, after a parser fix or a corrected mapping (Plan 3
/// Task 9). Scoped. By the row's <c>Format</c>: <c>adf</c> parses the stored bytes; <c>email</c> loads the stored MIME message and
/// extracts the ADF part with <see cref="IMimeLeadExtractor"/> first; any other format (never rejected by intake) stays rejected
/// <c>unsupported-format</c>. A parser that throws is <c>parse-error</c>.
/// <para>
/// <b>Accepted path</b> (matches <c>LeadIntake.AcceptAsync</c>'s accepted path): in one transaction the row moves
/// <c>Rejected → Received</c> (guarded in the UPDATE itself, so two concurrent reprocesses cannot both win) with <c>ParsedJson</c> set
/// and the reject reason cleared, <c>crm.lead.received</c> is enqueued, and the reconcile job is scheduled 15 minutes on. Processing
/// then happens in the Workers like any received lead (not synchronously, so a slow or failing processor never fails this request and
/// the reconcile safety net covers it). A still-rejected payload keeps its status and records the new reason. The parse runs before
/// the transaction, so no lock is held while parsing.
/// </para>
/// <para>
/// The rooftop is the one intake stored on the row (never the caller's choice); it must be in <c>allowedRooftops</c> (the caller's
/// <c>crm.configure</c> rooftops), else the payload is not found (404, before the status is revealed).
/// Logs ids and fixed reason codes only.
/// </para>
/// </summary>
public sealed class RawLeadReprocessor(
    PlatformDbContext db, IJobScheduler jobs, IAdfLeadParser parser, IMimeLeadExtractor extractor, TimeProvider time,
    ILogger<RawLeadReprocessor> logger)
{
    private static readonly ParserOptions MimeParserOptions = new() { MaxMimeDepth = 16 };

    public async Task<ReprocessResult> ReprocessAsync(Guid rawPayloadId, IReadOnlySet<Guid> allowedRooftops, CancellationToken ct)
    {
        var row = await db.Set<LeadRawPayload>().AsNoTracking().Where(r => r.Id == rawPayloadId)
            .Select(r => new { r.Format, r.Payload, r.ProcessingStatus, r.RooftopId }).SingleOrDefaultAsync(ct);
        // First check, before anything about the row is revealed: a payload with no stored rooftop (older than the column) or at a
        // rooftop the caller does not configure is simply not found.
        if (row is null || row.RooftopId is not { } rooftopId || !allowedRooftops.Contains(rooftopId))
            return new ReprocessResult(ReprocessOutcome.NotFound);
        if (row.ProcessingStatus != LeadRawPayloadStatus.Rejected)
            return new ReprocessResult(ReprocessOutcome.NotRejected);

        var (lead, reason) = Parse(row.Format, LeadIntake.DecodePayload(row.Payload), rawPayloadId, rooftopId);
        var now = time.GetUtcNow().UtcDateTime;
        var actor = db.Tenant.UserId;
        var rejected = LeadRawPayloadStatus.Rejected;

        var result = await LeadTransaction.RunAsync(db, async token =>
        {
            if (lead is null)
            {
                var kept = await db.Set<LeadRawPayload>().Where(r => r.Id == rawPayloadId && r.ProcessingStatus == rejected)
                    .ExecuteUpdateAsync(u => u.SetProperty(r => r.RejectReason, reason).SetProperty(r => r.UpdatedAt, now).SetProperty(r => r.UpdatedBy, actor), token);
                return kept == 0
                    ? new ReprocessResult(ReprocessOutcome.NotRejected)
                    : new ReprocessResult(ReprocessOutcome.StillRejected, reason);
            }

            var parsedJson = JsonSerializer.Serialize(lead, LeadIntake.ParsedJsonOptions);
            var moved = await db.Set<LeadRawPayload>().Where(r => r.Id == rawPayloadId && r.ProcessingStatus == rejected)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.ProcessingStatus, LeadRawPayloadStatus.Received)
                    .SetProperty(r => r.RejectReason, (string?)null)
                    .SetProperty(r => r.ParsedJson, parsedJson)
                    .SetProperty(r => r.ReconcileAttempts, 0)
                    .SetProperty(r => r.UpdatedAt, now)
                    .SetProperty(r => r.UpdatedBy, actor), token);
            if (moved == 0)
                return new ReprocessResult(ReprocessOutcome.NotRejected);

            db.Outbox.Enqueue(LeadReceived.RoutingKey, lead, lead.RooftopId);
            await jobs.ScheduleAsync(CrmEvents.ReconcileJob, rawPayloadId, now + LeadReconcileJobHandler.Interval, token);
            return new ReprocessResult(ReprocessOutcome.Accepted);
        }, ct);

        logger.LogInformation("Reprocess of raw lead payload {RawPayloadId} (format {Format}): {Outcome}{Reason}.",
            rawPayloadId, row.Format, result.Outcome, result.Reason is null ? "" : " (" + result.Reason + ")");
        return result;
    }

    /// <summary>The lead, or null with a fixed reason code. Never throws.</summary>
    private (LeadReceived? Lead, string? Reason) Parse(string format, byte[] bytes, Guid rawPayloadId, Guid rooftopId)
    {
        try
        {
            byte[]? adf = bytes;
            switch (format)
            {
                case "adf":
                    break;
                case "email":
                    using (var stream = new MemoryStream(bytes, writable: false))
                    using (var message = MimeMessage.Load(MimeParserOptions, stream))
                    {
                        adf = extractor.Extract(message).AdfBytes;
                    }
                    if (adf is null)
                        return (null, "no-adf");
                    break;
                default:
                    return (null, "unsupported-format");
            }

            using var buffered = new MemoryStream(adf, writable: false);
            return parser.Parse(buffered, 1_048_576) switch
            {
                AdfParseResult.Ok ok => (ok.Lead.ToLeadReceived(rawPayloadId, rooftopId), null),
                AdfParseResult.Rejected rejected => (null, rejected.Reason),
                _ => (null, "parse-error"),
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("Reprocess parse of raw lead payload {RawPayloadId} failed with {ExceptionType}.", rawPayloadId, ex.GetType().Name);
            return (null, "parse-error");
        }
    }
}
