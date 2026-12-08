using System.Text.Json;
using DealerPlatform.Messaging.Consumers;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Messaging.Outbox;

/// <summary>
/// Publishes undispatched <c>platform.OutboxMessage</c> rows (all tenants; the dp_relay login sees every tenant's rows).
/// Delivery is at-least-once: a crash after publishing and before the commit re-publishes the same <c>MessageId</c>
/// (the outbox row Id), which consumers absorb through inbox idempotency.
/// An event no queue is bound for is NOT a failure: the domain exchange's alternate exchange routes it to dp.unrouted and the broker
/// confirms it, so it is marked dispatched (ruling R19).
/// Failure classification: <see cref="UnroutableMessageException"/> (only when dp.unrouted is missing), <see cref="ArgumentException"/> (bad routing key) and
/// <see cref="JsonException"/> are message-specific, so the row's Attempts is incremented and the batch continues.
/// Anything else (not confirmed, connection errors) is probed: if the broker answers (<see cref="IBrokerProbe"/>) the failure is
/// treated as message-specific; otherwise it is broker-level: Attempts is NOT incremented (an outage must never
/// poison valid events), the batch stops with its rows untouched, and polling backs off exponentially up to MaxBackoff.
/// A row whose Attempts reaches MaxAttempts is stamped PoisonedAt in the same statement, which removes it from the undispatched index and from selection.
/// ADO.NET on purpose: dp_relay may update only (DispatchedAt, Attempts, PoisonedAt), and EF would stamp UpdatedAt.
/// Logs ids, routing keys and exception type chains (<see cref="ConsumerHost.Describe"/>), never an exception object, its message or a
/// payload: a serialiser or broker error can quote payload bytes (final review).
/// </summary>
public sealed class OutboxRelay(
    IEventPublisher publisher,
    string connectionString,
    OutboxRelayOptions options,
    ILogger<OutboxRelay> logger) : BackgroundService
{
    private const string SelectSql = """
        SELECT TOP (@batch) Id, TenantId, Type, RoutingKey, RooftopId, CorrelationId, PayloadJson, OccurredAt, Attempts
        FROM platform.OutboxMessage WITH (UPDLOCK, READPAST, ROWLOCK)
        WHERE DispatchedAt IS NULL AND PoisonedAt IS NULL AND Attempts < @max
        ORDER BY OccurredAt, TenantId, Id; -- served by the filtered index IX_Outbox_Undispatched (rows with DispatchedAt or PoisonedAt set are not in it)
        """;

    /// <summary>Test hook: runs after a row was published and before its mark/commit (simulates a crash).</summary>
    internal Func<CancellationToken, Task>? AfterPublishBeforeCommit { get; set; }

    /// <summary>Current outage backoff; zero when the last batch did not hit a broker-level failure.</summary>
    internal TimeSpan Backoff { get; private set; }

    private sealed record Row(
        Guid Id, Guid TenantId, string Type, string RoutingKey, Guid? RooftopId, Guid CorrelationId,
        string PayloadJson, DateTime OccurredAt, int Attempts);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var dispatched = 0;
            try
            {
                dispatched = await RelayOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (stoppingToken.IsCancellationRequested)
            {
                // Plan 4 Task 15: the host is stopping. Cancelling the batch's command surfaces as a SqlException (3980, "batch aborted"), a
                // closed connection or similar rather than as a cancellation; the transaction rolled back and the rows stay pending for the next
                // relay (what the broker already confirmed is redelivered and absorbed by the inbox). A clean stop, not an error.
                logger.LogInformation("Outbox relay stopping: the batch in progress ended with {Error}; its rows stay pending.", ConsumerHost.Describe(ex));
                return;
            }
            catch (Exception ex)
            {
                logger.LogError("Outbox relay batch failed ({Error}).", ConsumerHost.Describe(ex));
            }

            var delay = Backoff > TimeSpan.Zero ? Backoff : dispatched == 0 ? options.PollInterval : TimeSpan.Zero;
            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Processes one batch; returns the number of messages dispatched.</summary>
    public async Task<int> RelayOnceAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        var rows = new List<Row>();
        await using (var select = new SqlCommand(SelectSql, conn, tx))
        {
            select.Parameters.AddWithValue("@batch", options.BatchSize);
            select.Parameters.AddWithValue("@max", options.MaxAttempts);
            await using var reader = await select.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new Row(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5), reader.GetString(6),
                    DateTime.SpecifyKind(reader.GetDateTime(7), DateTimeKind.Utc), reader.GetInt32(8)));
            }
        }

        var dispatched = 0;
        var brokerDown = false;
        try
        {
            foreach (var row in rows)
            {
                var published = false;
                try
                {
                    using var payload = JsonDocument.Parse(row.PayloadJson);
                    await publisher.PublishAsync(
                        new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId,
                            row.CorrelationId, row.OccurredAt, payload.RootElement.Clone()),
                        ct);
                    published = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is UnroutableMessageException or ArgumentException or JsonException)
                {
                    logger.LogWarning("Outbox message {MessageId} for tenant {TenantId} (correlation {CorrelationId}) cannot be published ({RoutingKey}): {Error}.",
                        row.Id, row.TenantId, row.CorrelationId, row.RoutingKey, ConsumerHost.Describe(ex));
                }
                catch (Exception ex) when (ex is not SqlException)
                {
                    // Broker-level type of failure. If the broker answers a probe, the message itself is at fault (R6).
                    if (!await BrokerHealthyAsync(row, ct))
                    {
                        Backoff = Backoff == TimeSpan.Zero ? options.PollInterval : TimeSpan.FromTicks(Math.Min(Backoff.Ticks * 2, options.MaxBackoff.Ticks));
                        logger.LogWarning("Broker unavailable while publishing outbox message {MessageId} for tenant {TenantId} (correlation {CorrelationId}): {Error}; batch stopped, retrying in {Backoff}.",
                            row.Id, row.TenantId, row.CorrelationId, ConsumerHost.Describe(ex), Backoff);
                        brokerDown = true;
                        break;
                    }

                    logger.LogWarning("Outbox message {MessageId} for tenant {TenantId} (correlation {CorrelationId}) failed while the broker is healthy ({Error}); treating it as message-specific ({RoutingKey}).",
                        row.Id, row.TenantId, row.CorrelationId, ConsumerHost.Describe(ex), row.RoutingKey);
                }

                if (published)
                {
                    if (AfterPublishBeforeCommit is { } hook) await hook(ct);
                    // Not cancellable: the broker confirmed this row, so its mark must not be lost to a shutdown.
                    await ExecAsync(conn, tx, "UPDATE platform.OutboxMessage SET DispatchedAt = SYSUTCDATETIME() WHERE Id = @id AND TenantId = @t", row, CancellationToken.None);
                    dispatched++;
                    continue;
                }

                await ExecAsync(conn, tx, """
                    UPDATE platform.OutboxMessage
                    SET Attempts = Attempts + 1,
                        PoisonedAt = CASE WHEN Attempts + 1 >= @max THEN SYSUTCDATETIME() ELSE PoisonedAt END
                    WHERE Id = @id AND TenantId = @t
                    """, row, CancellationToken.None, options.MaxAttempts);
                if (row.Attempts + 1 >= options.MaxAttempts)
                    logger.LogError("OutboxMessagePoisoned {Id} {TenantId} {CorrelationId} {RoutingKey}", row.Id, row.TenantId, row.CorrelationId, row.RoutingKey);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown mid-batch: keep what the broker already confirmed, avoiding routine duplicates on every deploy.
            try { await tx.CommitAsync(CancellationToken.None); } catch (Exception ex) { logger.LogWarning("Could not commit partial outbox batch on shutdown ({Error}).", ConsumerHost.Describe(ex)); }
            throw;
        }

        // Not cancellable either: a shutdown during the broker probe ends the batch here, and the rows the broker already confirmed
        // must still be marked (a cancelled commit would roll them back and publish them again).
        await tx.CommitAsync(CancellationToken.None);
        if (!brokerDown) Backoff = TimeSpan.Zero;
        return dispatched;
    }

    private async Task<bool> BrokerHealthyAsync(Row row, CancellationToken ct)
    {
        if (publisher is not IBrokerProbe probe) return false;
        var exchange = row.RoutingKey.Split('.')[0];
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try { return await probe.IsHealthyAsync(exchange, timeout.Token); }
        catch (Exception) { return false; }
    }

    private static async Task ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, Row row, CancellationToken ct, int? maxAttempts = null)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        if (maxAttempts is { } max) cmd.Parameters.AddWithValue("@max", max);
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@t", row.TenantId);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
