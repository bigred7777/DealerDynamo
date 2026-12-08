using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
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
    ILogger<ConsumerHost> logger,
    TimeProvider time) : BackgroundService
{
    public const string TenantHeader = "x-tenant-id";
    public const string RetryCountHeader = "x-retry-count";
    public const string ParkedReasonHeader = "x-parked-reason";
    /// <summary>UTC ticks (long) of the first transient failure of this message; set once, carried by every later republish (R7 age limit).</summary>
    public const string TransientFirstSeenHeader = "x-transient-first-seen";
    /// <summary>Number of transient republishes so far (int); drives the every-10th-cycle Error log.</summary>
    public const string TransientCyclesHeader = "x-transient-cycles";
    public const string TransientTimeoutReason = "transient-timeout";

    /// <summary>Meter name of <see cref="TransientCycles"/>.</summary>
    public const string MeterName = "DealerPlatform.Messaging";
    private static readonly Meter ConsumerMeter = new(MeterName);
    private static readonly Counter<long> TransientCycles = ConsumerMeter.CreateCounter<long>(
        "dp.consumer.transient_cycles", unit: "{cycle}", description: "Messages sent around the retry loop again because of an infrastructure (transient) failure.");
    private const int TransientErrorEvery = 10;

    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private readonly Dictionary<string, IChannel> _channels = [];
    private readonly object _channelsLock = new();
    private readonly Dictionary<string, RestartState> _restarts = [];
    private IChannel? _publishChannel;

    // Controller rulings R7/R8. -1, 40 and 10061 (refused TCP connect) are always transient.
    private static readonly HashSet<int> TransientSqlNumbers =
        [-2, -1, 40, 53, 64, 233, 1205, 4060, 10053, 10054, 10060, 10061, 40197, 40501, 40613, 49918];

    // 0, 121 and 258 are also ordinary command/compile errors: transient only with a client/connection-level error (Class >= 20).
    private static readonly HashSet<int> TransientWhenConnectionLevel = [0, 121, 258];

    private sealed class RestartState
    {
        public DateTime LastRestartUtc;
        public TimeSpan Delay = TimeSpan.FromMilliseconds(250);
    }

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
                logger.LogWarning("Consumer host could not start its consumers ({Error}); retrying in {Delay}.", Describe(ex), delay);
                await DisposeChannelsAsync();
                try { await Task.Delay(delay, stoppingToken); } catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
            }
        }

        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// Shared topology is all-or-nothing (the host retries it as a whole). Each handler then starts on its own: one whose queue or
    /// bindings cannot be declared, or whose subscription fails, is handed to its own backoff loop, so it never keeps the other
    /// handlers from starting (finding N1, startup path).
    /// </summary>
    private async Task StartConsumersAsync(List<IIntegrationEventHandler> handlerList, CancellationToken ct)
    {
        var conn = await connection.GetAsync(ct);
        await using (var setup = await conn.CreateChannelAsync(cancellationToken: ct))
            await Topology.DeclareAsync(setup, ct);

        foreach (var handler in handlerList)
        {
            try
            {
                await DeclareAndStartConsumerAsync(conn, handler, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Consumer {Consumer} could not start ({Error}); retrying it on its own.", handler.Name, Describe(ex));
                RestartState state;
                TimeSpan delay;
                lock (_channelsLock)
                {
                    if (!_restarts.TryGetValue(handler.Name, out state!)) _restarts[handler.Name] = state = new RestartState();
                    state.LastRestartUtc = DateTime.UtcNow;
                    delay = state.Delay;
                }
                _ = Task.Run(async () =>
                {
                    try { await KeepStartingAsync(handler, state, delay, recent: true, ct); }
                    catch (OperationCanceledException) { }
                    catch (Exception loopEx) { logger.LogError("Consumer {Consumer} restart failed ({Error}).", handler.Name, Describe(loopEx)); }
                }, CancellationToken.None);
            }
        }
    }

    private async Task DeclareAndStartConsumerAsync(IConnection conn, IIntegrationEventHandler handler, CancellationToken ct)
    {
        await using (var setup = await conn.CreateChannelAsync(cancellationToken: ct))
            await Topology.DeclareConsumerQueueAsync(setup, QueueName(handler), handler.Bindings, options.RetryDelays, ct);
        await StartConsumerAsync(conn, handler, ct);
    }

    private async Task StartConsumerAsync(IConnection conn, IIntegrationEventHandler handler, CancellationToken ct)
    {
        var queue = QueueName(handler);
        var channel = await conn.CreateChannelAsync(cancellationToken: ct);
        var registered = false;
        try
        {
            await channel.BasicQosAsync(0, options.Prefetch, false, ct);
            var consumer = new AsyncEventingBasicConsumer(channel);
            consumer.ReceivedAsync += (_, ea) => OnMessageAsync(handler, channel, ea, ct);
            // Broker-side channel close (not connection loss: automatic recovery handles that) or queue deletion.
            channel.ChannelShutdownAsync += (_, args) =>
            {
                if (!ct.IsCancellationRequested && args.Initiator == ShutdownInitiator.Peer && args.ReplyCode != 320)
                    RestartInBackground(handler, channel, "channel closed by broker", ct);
                return Task.CompletedTask;
            };
            consumer.UnregisteredAsync += (_, _) =>
            {
                // Only a genuine broker basic.cancel: closures (ours, or connection loss with automatic recovery) are the shutdown handler's business.
                if (!ct.IsCancellationRequested && channel.IsOpen) RestartInBackground(handler, channel, "consumer cancelled by broker", ct);
                return Task.CompletedTask;
            };
            lock (_channelsLock) _channels[handler.Name] = channel;
            registered = true;
            await channel.BasicConsumeAsync(queue, autoAck: false, consumer, ct);
        }
        catch (Exception ex)
        {
            bool owned;
            lock (_channelsLock)
            {
                owned = _channels.TryGetValue(handler.Name, out var c) && c == channel;
                if (owned) _channels.Remove(handler.Name);
            }
            await channel.DisposeAsync();
            // A registered channel that is no longer ours was claimed by the shutdown handler's restart (the broker closed it
            // mid-subscribe): that restart now owns this handler, so the caller must not start a second loop for it.
            if (registered && !owned && ex is not OperationCanceledException) return;
            throw;
        }
    }

    /// <summary>Never awaited from inside a channel callback: closing a channel waits for its dispatcher.</summary>
    private void RestartInBackground(IIntegrationEventHandler handler, IChannel failed, string why, CancellationToken ct) =>
        _ = Task.Run(async () =>
        {
            try { await RestartConsumerAsync(handler, failed, why, ct); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { logger.LogError("Consumer {Consumer} restart failed ({Error}).", handler.Name, Describe(ex)); }
        }, CancellationToken.None);

    /// <summary>
    /// Replaces a handler's consumer channel: closing the old one makes the broker redeliver its unacked messages
    /// (the inbox absorbs the repeats). The failed channel is swapped out under a short lock (so several failure signals
    /// for one channel cause one restart); the backoff loop then runs per handler, never blocking another handler's restart.
    /// A restart soon after the previous one starts with a growing delay so a persistent failure cannot hot-loop.
    /// </summary>
    private async Task RestartConsumerAsync(IIntegrationEventHandler handler, IChannel failed, string why, CancellationToken ct)
    {
        RestartState state;
        TimeSpan delay;
        bool recent;
        lock (_channelsLock)
        {
            if (!_channels.TryGetValue(handler.Name, out var current) || current != failed) return;
            _channels.Remove(handler.Name);
            if (!_restarts.TryGetValue(handler.Name, out state!)) _restarts[handler.Name] = state = new RestartState();
            recent = DateTime.UtcNow - state.LastRestartUtc < TimeSpan.FromSeconds(30);
            state.LastRestartUtc = DateTime.UtcNow;
            delay = recent ? state.Delay : TimeSpan.FromMilliseconds(250);
        }

        logger.LogWarning("Restarting consumer {Consumer}: {Reason}.", handler.Name, why);
        try { await failed.DisposeAsync(); } catch (Exception) { /* already closed */ }

        await KeepStartingAsync(handler, state, delay, recent, ct);
    }

    /// <summary>Declares the handler's queue and subscribes, with backoff, until it succeeds or the host stops.</summary>
    private async Task KeepStartingAsync(IIntegrationEventHandler handler, RestartState state, TimeSpan delay, bool recent, CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (first && recent) await Task.Delay(delay, ct);
                first = false;
                var conn = await connection.GetAsync(ct);
                await using (var setup = await conn.CreateChannelAsync(cancellationToken: ct))
                    await Topology.DeclareAsync(setup, ct);
                await DeclareAndStartConsumerAsync(conn, handler, ct);
                lock (_channelsLock) state.Delay = recent ? TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10)) : TimeSpan.FromMilliseconds(250);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                first = false;
                logger.LogWarning("Consumer {Consumer} could not restart ({Error}); retrying in {Delay}.", handler.Name, Describe(ex), delay);
                lock (_channelsLock) state.Delay = delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 10));
                try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private async Task OnMessageAsync(IIntegrationEventHandler handler, IChannel channel, BasicDeliverEventArgs ea, CancellationToken ct)
    {
        try
        {
            await ProcessAsync(handler, QueueName(handler), channel, ea, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down: the message stays unacked and is redelivered; the inbox makes that safe.
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            // Plan 4 Task 15: shutting down, and the channel or the database went first (AlreadyClosedException, a cancelled command's
            // SqlException). The message stays unacked and the broker redelivers it to the next consumer: a clean stop, not an error.
            logger.LogInformation("Consumer {Consumer} stopping: message {MessageId} left unsettled ({Error}); it is redelivered.",
                handler.Name, ea.BasicProperties.MessageId, Describe(ex));
        }
        catch (Exception ex)
        {
            // Could not settle (republish or ack failed): never leave the delivery dangling. Replace this consumer's
            // channel so the broker redelivers everything unacked on it.
            logger.LogError("Consumer {Consumer} could not settle message {MessageId} ({Error}); restarting the consumer for redelivery.",
                handler.Name, ea.BasicProperties.MessageId, Describe(ex));
            RestartInBackground(handler, channel, "could not settle a message", ct);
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

        IDbContextTransaction? tx = null;
        var duplicate = false;
        try
        {
            tx = await db.Database.BeginTransactionAsync(ct);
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
                duplicate = true;
            }

            if (!duplicate)
            {
                await handler.HandleAsync(envelope, db, ct);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (tx is not null)
            {
                try { await tx.RollbackAsync(CancellationToken.None); }
                catch (Exception rollbackEx) { logger.LogWarning("Rollback failed for message {MessageId} ({Error}).", envelope.MessageId, Describe(rollbackEx)); }
            }

            // Plan 4 Task 15: stopping. A cancelled command fails as a SqlException (3980) or a closed connection rather than a cancellation;
            // that says nothing about the message, so no retry is counted and nothing is republished: it stays unacked and is redelivered.
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException("The consumer host is stopping.", ex, ct);

            if (IsTransient(ex) && options.RetryDelays.Count > 0)
            {
                // Infrastructure trouble (DB down, deadlock, timeout) says nothing about the message: do not burn a retry.
                // But it must not cycle forever: past MaxTransientAge it is parked for an operator.
                var nowTicks = time.GetUtcNow().UtcTicks;
                var firstSeen = ReadLongHeader(props, TransientFirstSeenHeader) is { } seen && seen > 0 && seen <= nowTicks ? seen : nowTicks;
                var age = TimeSpan.FromTicks(nowTicks - firstSeen);
                if (age > options.MaxTransientAge)
                {
                    logger.LogWarning("Transient failure ({Error}) for consumer {Consumer} message {MessageId} lasted {Age}, longer than {MaxAge}; parking it.",
                        Describe(ex), handler.Name, envelope.MessageId, age, options.MaxTransientAge);
                    await ParkAsync(handler, queue, ea, retryCount, TransientTimeoutReason, envelope.TenantId, envelope.CorrelationId, ct);
                }
                else
                {
                    var cycles = (ReadLongHeader(props, TransientCyclesHeader) is { } c && c > 0 ? (int)Math.Min(c, int.MaxValue - 1) : 0) + 1;
                    TransientCycles.Add(1, new KeyValuePair<string, object?>("consumer", handler.Name));
                    var level = cycles % TransientErrorEvery == 0 ? LogLevel.Error : LogLevel.Warning;
                    logger.Log(level, "Transient failure ({Error}) for consumer {Consumer} message {MessageId}; cycle {Cycle}, first seen {Age} ago; sent to the first retry queue without consuming a retry.",
                        Describe(ex), handler.Name, envelope.MessageId, cycles, age);
                    var firstRetry = Topology.RetryQueueName(queue, 1, options.RetryDelays[0]);
                    await RepublishAsync(Topology.RetryExchange, firstRetry, ea, retryCount, reason: null, ct,
                        new Dictionary<string, object?> { [TransientFirstSeenHeader] = firstSeen, [TransientCyclesHeader] = cycles });
                }
            }
            else
            {
                logger.LogWarning("Consumer {Consumer} failed message {MessageId} (attempt {Attempt}): {Error}.", handler.Name, envelope.MessageId, retryCount + 1, Describe(ex));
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
            }
        }
        finally
        {
            if (tx is not null) await tx.DisposeAsync();
        }

        if (duplicate)
            logger.LogInformation("Duplicate message {MessageId} for consumer {Consumer} skipped.", envelope.MessageId, handler.Name);
        await channel.BasicAckAsync(ea.DeliveryTag, false, ct);
    }

    /// <summary>
    /// A handler failure for the log, without any exception message (M4): SQL and handler messages can carry key values (an email,
    /// a VIN) and payload data. The exception types along the inner-exception chain, with each <see cref="SqlException.Number"/>,
    /// e.g. <c>DbUpdateException &gt; SqlException #2627</c>, are enough to tell a duplicate key from a deadlock or a bug.
    /// </summary>
    internal static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 5; e = e.InnerException)
            parts.Add(e is SqlException sql ? $"{nameof(SqlException)} #{sql.Number}" : e.GetType().Name);
        return string.Join(" > ", parts);
    }

    /// <summary>Classifies a SQL error number given the highest error class in the exception (R7/R8).</summary>
    internal static bool IsTransientSql(int number, int maxClass) =>
        TransientSqlNumbers.Contains(number) || (TransientWhenConnectionLevel.Contains(number) && maxClass >= 20);

    /// <summary>
    /// Whether <paramref name="ex"/> is a transient failure (a timeout, or a SQL error such as 1205 deadlock victim or a dropped
    /// connection, directly or wrapped by EF): the work is retried without consuming a retry. Shared with the Workers' SchedulerHost.
    /// </summary>
    public static bool IsTransient(Exception ex) => ex switch
    {
        TimeoutException => true,
        SqlException sql => IsTransientSql(sql.Number, sql.Errors.Cast<SqlError>().Select(e => (int)e.Class).DefaultIfEmpty(0).Max()),
        DbUpdateException or InvalidOperationException => ex.InnerException is not null && IsTransient(ex.InnerException),
        _ => false,
    };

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
    private async Task RepublishAsync(
        string exchange, string routingKey, BasicDeliverEventArgs ea, int retryCount, string? reason, CancellationToken ct,
        IReadOnlyDictionary<string, object?>? extraHeaders = null)
    {
        var src = ea.BasicProperties;
        var headers = new Dictionary<string, object?>();
        if (src.Headers is not null)
            foreach (var (key, value) in src.Headers)
                if (key != "x-death") headers[key] = value;
        headers[RetryCountHeader] = retryCount;
        if (reason is not null) headers[ParkedReasonHeader] = reason;
        if (extraHeaders is not null)
            foreach (var (key, value) in extraHeaders) headers[key] = value;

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

        // A blocked broker (memory/disk alarm) must not hold the handler's dispatch slot forever.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.RepublishConfirmTimeout);
        try
        {
            await _publishGate.WaitAsync(timeout.Token);
            try
            {
                if (_publishChannel is not { IsOpen: true })
                {
                    if (_publishChannel is not null) await _publishChannel.DisposeAsync();
                    var conn = await connection.GetAsync(timeout.Token);
                    _publishChannel = await conn.CreateChannelAsync(
                        new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true), timeout.Token);
                }

                // mandatory: an unroutable retry/parking copy throws, so the original is NOT acked and nothing is lost.
                await _publishChannel.BasicPublishAsync(exchange, routingKey, mandatory: true, copy, ea.Body, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Confirm state of this channel is unknown; use a fresh one next time.
                var stale = _publishChannel;
                _publishChannel = null;
                if (stale is not null) { try { await stale.DisposeAsync(); } catch (Exception) { } }
                throw;
            }
            finally { _publishGate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Broker did not confirm the republish of message {src.MessageId} within {options.RepublishConfirmTimeout}.");
        }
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

    private static long? ReadLongHeader(IReadOnlyBasicProperties props, string key)
    {
        if (props.Headers is null || !props.Headers.TryGetValue(key, out var value)) return null;
        return value switch
        {
            long l => l,
            int i => i,
            byte[] b when long.TryParse(Encoding.UTF8.GetString(b), out var parsed) => parsed,
            _ => null,
        };
    }

    private static int ReadRetryCount(IReadOnlyBasicProperties props)
    {
        if (props.Headers is null || !props.Headers.TryGetValue(RetryCountHeader, out var value)) return 0;
        return value switch
        {
            int i => Math.Max(0, i),
            long l => (int)Math.Clamp(l, 0, int.MaxValue),
            byte[] b when int.TryParse(Encoding.UTF8.GetString(b), out var parsed) => Math.Max(0, parsed),
            _ => 0,
        };
    }

    private static bool IsUniqueViolation(Exception ex) =>
        ex is SqlException { Number: 2601 or 2627 } || ex.InnerException is SqlException { Number: 2601 or 2627 };

    private async Task DisposeChannelsAsync()
    {
        IChannel[] all;
        lock (_channelsLock)
        {
            all = [.. _channels.Values];
            _channels.Clear();
        }

        foreach (var channel in all)
        {
            try { await channel.DisposeAsync(); } catch (Exception) { /* shutting down */ }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await DisposeChannelsAsync();
        if (_publishChannel is not null) await _publishChannel.DisposeAsync();
    }
}
