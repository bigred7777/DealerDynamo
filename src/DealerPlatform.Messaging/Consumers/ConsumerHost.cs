using System.Text;
using System.Text.Json;
using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DealerPlatform.Messaging.Consumers;

/// <summary>
/// Runs every registered <see cref="IIntegrationEventHandler"/> on its own queue "dp.{Name}" (manual ack).
/// Per message: a NEW DI scope, <see cref="MessageTenantContext"/> set from the envelope, then ONE transaction holding
/// the inbox INSERT, the handler's work and SaveChanges; the message is acked only after the commit.
/// Failure handling never nack-requeues (quorum queues drop messages past x-delivery-limit): a failed message is
/// republished to its retry queue (or the parking queue) and the original is acked. A crash mid-message leaves it
/// unacked, so the broker redelivers it and the inbox keeps the handler's effects idempotent.
/// Messages that cannot be attributed to a tenant (no/invalid x-tenant-id, bad envelope, header/envelope mismatch) are
/// parked at once: retrying cannot fix them. Messages are processed one at a time per handler (channel dispatch concurrency 1).
/// </summary>
public sealed class ConsumerHost(
    RabbitMqConnection connection,
    IServiceScopeFactory scopes,
    IEnumerable<IIntegrationEventHandler> handlers,
    ConsumerOptions options,
    ILogger<ConsumerHost> logger) : BackgroundService
{
    public const string TenantHeader = "x-tenant-id";
    public const string RetryCountHeader = "x-retry-count";
    public const string ParkedReasonHeader = "x-parked-reason";

    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly List<IChannel> _channels = [];
    private IChannel? _publishChannel;

    public static string QueueName(IIntegrationEventHandler handler) => $"dp.{handler.Name}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var handlerList = handlers.ToList();
        var duplicate = handlerList.GroupBy(h => h.Name).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
            throw new InvalidOperationException($"Two integration event handlers are named '{duplicate.Key}'.");
        if (handlerList.Any(h => string.IsNullOrWhiteSpace(h.Name) || h.Name.Length > 100))
            throw new InvalidOperationException("Handler names must be 1-100 characters (they are the inbox Consumer value).");

        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await StartConsumersAsync(handlerList, stoppingToken);
                break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Consumer host could not start its consumers; retrying in {Delay}.", delay);
                await DisposeChannelsAsync();
                try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    private async Task StartConsumersAsync(List<IIntegrationEventHandler> handlerList, CancellationToken ct)
    {
        var conn = await connection.GetAsync(ct);
        await using (var setup = await conn.CreateChannelAsync(cancellationToken: ct))
        {
            await Topology.DeclareAsync(setup, ct);
            foreach (var handler in handlerList)
                await Topology.DeclareConsumerQueueAsync(setup, QueueName(handler), handler.Bindings, options.RetryDelays, ct);
        }

        foreach (var handler in handlerList)
        {
            var queue = QueueName(handler);
            var channel = await conn.CreateChannelAsync(cancellationToken: ct);
            _channels.Add(channel);
            await channel.BasicQosAsync(0, options.Prefetch, false, ct);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, ea) => OnMessageAsync(handler, queue, channel, ea, ct);
            await channel.BasicConsumeAsync(queue, autoAck: false, consumer, ct);
        }
    }

    private async Task OnMessageAsync(IIntegrationEventHandler handler, string queue, IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        try
        {
            await ProcessAsync(handler, queue, channel, ea, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: the message stays unacked and is redelivered; the inbox makes that safe.
        }
        catch (Exception ex)
        {
            // Could not settle (e.g. broker unreachable while republishing): leave it unacked for redelivery.
            logger.LogError(ex, "Consumer {Consumer} could not settle message {MessageId}; it stays unacknowledged until redelivery.",
                handler.Name, ea.BasicProperties.MessageId);
        }
    }

    private async Task ProcessAsync(IIntegrationEventHandler handler, string queue, IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        var props = ea.BasicProperties;
        var retryCount = ReadRetryCount(props);

        if (!TryReadEnvelope(ea, out var envelope, out var reason))
        {
            await ParkAsync(handler, queue, ea, retryCount, reason, tenantId: null, correlationId: null, ct);
            await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
            return;
        }

        using var logScope = logger.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = envelope.TenantId, ["CorrelationId"] = envelope.CorrelationId,
            ["MessageId"] = envelope.MessageId, ["Consumer"] = handler.Name,
        });

        // A fresh scope per message: tenant and DbContext never outlive it and are never shared between messages.
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<MessageTenantContext>().Set(envelope.TenantId, envelope.CorrelationId);
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            try
            {
                var now = DateTime.UtcNow;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT platform.InboxMessage (Id, TenantId, MessageId, Consumer, ProcessedAt, CreatedAt, UpdatedAt)
                    VALUES ({Guid.NewGuid()}, {envelope.TenantId}, {envelope.MessageId}, {handler.Name}, {now}, {now}, {now})
                    """, ct);
            }
            catch (Exception ex) when (IsUniqueViolation(ex))
            {
                await tx.RollbackAsync(CancellationToken.None);
                logger.LogInformation("Duplicate message {MessageId} for consumer {Consumer} skipped.", envelope.MessageId, handler.Name);
                await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
                return;
            }

            await handler.HandleAsync(envelope, db, ct);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            try { await tx.RollbackAsync(CancellationToken.None); }
            catch (Exception rollbackEx) { logger.LogWarning(rollbackEx, "Rollback failed for message {MessageId}.", envelope.MessageId); }

            logger.LogWarning(ex, "Consumer {Consumer} failed message {MessageId} (attempt {Attempt}).", handler.Name, envelope.MessageId, retryCount + 1);
            if (retryCount < options.RetryDelays.Count)
            {
                var n = retryCount + 1;
                var retryQueue = Topology.RetryQueueName(queue, n, options.RetryDelays[retryCount]);
                await RepublishAsync(Topology.RetryExchange, retryQueue, ea, n, reason: null, ct);
            }
            else
            {
                await ParkAsync(handler, queue, ea, retryCount, ex.GetType().Name, envelope.TenantId, envelope.CorrelationId, ct);
            }

            await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
            return;
        }

        await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
    }

    private async Task ParkAsync(
        IIntegrationEventHandler handler, string queue, BasicDeliverEventArgs ea, int retryCount, string reason,
        Guid? tenantId, Guid? correlationId, CancellationToken ct)
    {
        var parking = $"{queue}.parking";
        await RepublishAsync(Topology.ParkingExchange, parking, ea, retryCount, reason, ct);
        logger.LogError("MessageParked {Consumer} {MessageId} {TenantId} {CorrelationId} {Reason}",
            handler.Name, ea.BasicProperties.MessageId, tenantId, correlationId, reason);
    }

    /// <summary>Publishes a confirmed copy (same body and AMQP properties) with the retry-count header set.</summary>
    private async Task RepublishAsync(string exchange, string routingKey, BasicDeliverEventArgs ea, int retryCount, string? reason, CancellationToken ct)
    {
        var src = ea.BasicProperties;
        var headers = new Dictionary<string, object?>();
        if (src.Headers is not null)
            foreach (var (key, value) in src.Headers)
                if (key != "x-death") headers[key] = value;
        headers[RetryCountHeader] = retryCount;
        if (reason is not null) headers[ParkedReasonHeader] = reason;

        var copy = new BasicProperties
        {
            ContentType = src.ContentType,
            ContentEncoding = src.ContentEncoding,
            CorrelationId = src.CorrelationId,
            MessageId = src.MessageId,
            Type = src.Type,
            AppId = src.AppId,
            DeliveryMode = DeliveryModes.Persistent,
            Headers = headers,
        };
        if (src.IsTimestampPresent()) copy.Timestamp = src.Timestamp;

        await _publishGate.WaitAsync(ct);
        try
        {
            if (_publishChannel is not { IsOpen: true })
            {
                if (_publishChannel is not null) await _publishChannel.DisposeAsync();
                var conn = await connection.GetAsync(ct);
                _publishChannel = await conn.CreateChannelAsync(
                    new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), ct);
            }

            // mandatory: an unroutable retry/parking copy throws, so the original is NOT acked and nothing is lost.
            await _publishChannel.BasicPublishAsync(exchange, routingKey, mandatory: true, copy, ea.Body, ct);
        }
        finally { _publishGate.Release(); }
    }

    private static bool TryReadEnvelope(BasicDeliverEventArgs ea, out IntegrationEvent envelope, out string reason)
    {
        envelope = null!;
        var header = ReadHeaderString(ea.BasicProperties, TenantHeader);
        if (header is null) { reason = "MissingTenantHeader"; return false; }
        if (!Guid.TryParse(header, out var headerTenant) || headerTenant == Guid.Empty) { reason = "InvalidTenantHeader"; return false; }

        try
        {
            envelope = JsonSerializer.Deserialize<IntegrationEvent>(ea.Body.Span, IntegrationEvent.JsonOptions)!;
        }
        catch (JsonException) { reason = "InvalidEnvelope"; return false; }
        if (envelope is null || envelope.MessageId == Guid.Empty) { reason = "InvalidEnvelope"; return false; }
        if (envelope.TenantId != headerTenant) { reason = "TenantMismatch"; return false; }
        reason = "";
        return true;
    }

    private static string? ReadHeaderString(IReadOnlyBasicProperties props, string key)
    {
        if (props.Headers is null || !props.Headers.TryGetValue(key, out var value)) return null;
        return value switch
        {
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            string s => s,
            _ => null,
        };
    }

    private static int ReadRetryCount(IReadOnlyBasicProperties props)
    {
        if (props.Headers is null || !props.Headers.TryGetValue(RetryCountHeader, out var value)) return 0;
        return value switch
        {
            int i => i,
            long l => (int)l,
            byte[] b when int.TryParse(Encoding.UTF8.GetString(b), out var parsed) => parsed,
            _ => 0,
        };
    }

    private static bool IsUniqueViolation(Exception ex) =>
        ex is SqlException { Number: 2601 or 2627 } || ex.InnerException is SqlException { Number: 2601 or 2627 };

    private async Task DisposeChannelsAsync()
    {
        foreach (var channel in _channels)
        {
            try { await channel.DisposeAsync(); } catch (Exception) { /* shutting down */ }
        }
        _channels.Clear();
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DisposeChannelsAsync();
        if (_publishChannel is not null) await _publishChannel.DisposeAsync();
    }
}
