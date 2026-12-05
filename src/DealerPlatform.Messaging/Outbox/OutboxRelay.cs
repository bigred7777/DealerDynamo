using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Messaging.Outbox;

/// <summary>
/// Publishes undispatched <c>platform.OutboxMessage</c> rows (all tenants; the dp_relay login sees every tenant's rows).
/// Delivery is at-least-once: a crash after publishing and before the commit re-publishes the same <c>MessageId</c>
/// (the outbox row Id), which consumers absorb through inbox idempotency.
/// Failure classification: <see cref="UnroutableMessageException"/>, <see cref="ArgumentException"/> (bad routing key) and
/// <see cref="JsonException"/> are message-specific, so the row's Attempts is incremented and the batch continues.
/// Anything else (not confirmed, connection errors) is broker-level: the row's Attempts is incremented and the batch stops.
/// ADO.NET on purpose: dp_relay may update only (DispatchedAt, Attempts), and EF would stamp UpdatedAt.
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
        WHERE DispatchedAt IS NULL AND Attempts < @max
        ORDER BY OccurredAt, Id;
        """;

    /// <summary>Test hook: runs after a row was published and before its mark/commit (simulates a crash).</summary>
    internal Func<CancellationToken, Task>? AfterPublishBeforeCommit { get; set; }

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
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox relay batch failed.");
            }

            if (dispatched == 0)
            {
                try { await Task.Delay(options.PollInterval, stoppingToken); }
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
        foreach (var row in rows)
        {
            bool stopBatch, published = false;
            try
            {
                using var payload = JsonDocument.Parse(row.PayloadJson);
                await publisher.PublishAsync(
                    new IntegrationEvent(row.Id, row.Type, row.RoutingKey, row.TenantId, row.RooftopId,
                        row.CorrelationId, row.OccurredAt, payload.RootElement.Clone()),
                    ct);
                published = true;
                stopBatch = false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is UnroutableMessageException or ArgumentException or JsonException)
            {
                logger.LogWarning(ex, "Outbox message {MessageId} for tenant {TenantId} cannot be published ({RoutingKey}).",
                    row.Id, row.TenantId, row.RoutingKey);
                stopBatch = false;
            }
            catch (Exception ex) when (ex is not SqlException)
            {
                logger.LogWarning(ex, "Broker-level failure publishing outbox message {MessageId} for tenant {TenantId}; stopping batch.",
                    row.Id, row.TenantId);
                stopBatch = true;
            }

            if (published)
            {
                if (AfterPublishBeforeCommit is { } hook) await hook(ct);
                await ExecAsync(conn, tx, "UPDATE platform.OutboxMessage SET DispatchedAt = SYSUTCDATETIME() WHERE Id = @id AND TenantId = @t", row, ct);
                dispatched++;
                continue;
            }

            await ExecAsync(conn, tx, "UPDATE platform.OutboxMessage SET Attempts = Attempts + 1 WHERE Id = @id AND TenantId = @t", row, ct);
            if (row.Attempts + 1 >= options.MaxAttempts)
                logger.LogError("OutboxMessagePoisoned {Id} {TenantId} {RoutingKey}", row.Id, row.TenantId, row.RoutingKey);
            if (stopBatch) break;
        }

        await tx.CommitAsync(ct);
        return dispatched;
    }

    private static async Task ExecAsync(SqlConnection conn, SqlTransaction tx, string sql, Row row, CancellationToken ct)
    {
        await using var cmd = new SqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("@id", row.Id);
        cmd.Parameters.AddWithValue("@t", row.TenantId);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
