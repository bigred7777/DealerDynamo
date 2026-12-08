using System.Diagnostics;
using System.Text.Json;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Outbox;
using DealerPlatform.Testing;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DealerPlatform.Platform.Tests.Messaging;

[Collection("platform")]
public class OutboxRelayTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record Rec(LogLevel Level, string Message);

    private sealed class ListLogger : ILogger<OutboxRelay>
    {
        public List<Rec> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add(new Rec(logLevel, formatter(state, exception)));
        }
    }

    private RabbitMqConnection NewConnection(string? uri = null) =>
        new(new RabbitMqOptions { Uri = uri ?? platform.Rabbit.AmqpUri, ClientName = "relay-test-" + Guid.NewGuid().ToString("N") });

    private OutboxRelay NewRelay(IEventPublisher publisher, ListLogger? logger = null, OutboxRelayOptions? options = null) =>
        new(publisher, platform.Sql.RelayConnectionString, options ?? new OutboxRelayOptions(), logger ?? new ListLogger());

    /// <summary>(Uses the relay login: RLS hides every tenant's rows from admin without tenant context.) The relay works on every tenant's rows, so each test starts from an empty undispatched set.</summary>
    private async Task DrainAsync() =>
        await Db.ExecAsync(platform.Sql.RelayConnectionString,
            "UPDATE platform.OutboxMessage SET DispatchedAt = SYSUTCDATETIME() WHERE DispatchedAt IS NULL");

    private async Task<Guid> InsertAsync(Guid tenantId, string routingKey, DateTime occurredAt, int attempts = 0)
    {
        var id = Guid.NewGuid();
        await using var conn = await Db.OpenAsync(platform.Sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(conn, """
            INSERT platform.OutboxMessage (Id, TenantId, Type, RoutingKey, CorrelationId, PayloadJson, OccurredAt, Attempts, CreatedAt, UpdatedAt)
            VALUES (@id, @t, @rk, @rk, @c, N'{"n":1}', @o, @a, SYSUTCDATETIME(), SYSUTCDATETIME())
            """, ("@id", id), ("@t", tenantId), ("@rk", routingKey), ("@c", Guid.NewGuid()), ("@o", occurredAt), ("@a", attempts));
        return id;
    }

    private async Task<(DateTime? DispatchedAt, int Attempts)> StateAsync(Guid id)
    {
        var rows = await Db.QueryAsync(platform.Sql.RelayConnectionString,
            "SELECT DispatchedAt, Attempts FROM platform.OutboxMessage WHERE Id = @id", ("@id", id));
        return ((DateTime?)rows.Single()[0], (int)rows.Single()[1]!);
    }

    private async Task<(string Queue, string Domain, string Entity)> QueueAsync(RabbitMqConnection connection)
    {
        var entity = "e" + Guid.NewGuid().ToString("N")[..10];
        var queue = "relay-" + entity;
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        await Topology.DeclareConsumerQueueAsync(ch, queue, [$"crm:crm.{entity}.*"], [], Ct);
        return (queue, "crm", entity);
    }

    private static async Task<List<IntegrationEvent>> ConsumeAsync(IChannel ch, string queue, int expected, TimeSpan? wait = null)
    {
        var got = new List<IntegrationEvent>();
        var deadline = Stopwatch.StartNew();
        while (got.Count < expected && deadline.Elapsed < (wait ?? TimeSpan.FromSeconds(20)))
        {
            var r = await ch.BasicGetAsync(queue, autoAck: true, Ct);
            if (r is null) { await Task.Delay(50); continue; }
            got.Add(JsonSerializer.Deserialize<IntegrationEvent>(r.Body.Span, IntegrationEvent.JsonOptions)!);
        }
        return got;
    }

    private async Task<(Guid, Guid)> TwoTenantsAsync()
    {
        var a = await TestData.SeedTenantAsync(platform.Sql, "RelayA " + Guid.NewGuid().ToString("N")[..8]);
        var b = await TestData.SeedTenantAsync(platform.Sql, "RelayB " + Guid.NewGuid().ToString("N")[..8]);
        return (a.TenantId, b.TenantId);
    }

    [Fact]
    public async Task Relay_publishes_all_tenants_messages_and_marks_them()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        var (queue, domain, entity) = await QueueAsync(connection);
        var (ta, tb) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var ida = await InsertAsync(ta, $"{domain}.{entity}.created", now);
        var idb = await InsertAsync(tb, $"{domain}.{entity}.created", now.AddMilliseconds(5));

        var dispatched = await NewRelay(publisher).RelayOnceAsync(Ct);

        Assert.Equal(2, dispatched);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var events = await ConsumeAsync(ch, queue, 2);
        Assert.Equal(new[] { ida, idb }.Order(), events.Select(e => e.MessageId).Order());
        Assert.Equal(new[] { ta, tb }.Order(), events.Select(e => e.TenantId).Order());
        Assert.NotNull((await StateAsync(ida)).DispatchedAt);
        Assert.NotNull((await StateAsync(idb)).DispatchedAt);
    }

    private sealed class SwitchablePublisher(IEventPublisher down, IEventPublisher up) : IEventPublisher
    {
        public bool BrokerUp { get; set; }
        public Task PublishAsync(IntegrationEvent e, CancellationToken ct) => (BrokerUp ? up : down).PublishAsync(e, ct);
    }

    [Fact]
    public async Task Broker_down_leaves_attempts_unchanged_and_backs_off()
    {
        await DrainAsync();
        await using var dead = NewConnection("amqp://guest:guest@127.0.0.1:1/");
        await using var deadPublisher = new EventPublisher(dead);
        await using var live = NewConnection();
        await using var livePublisher = new EventPublisher(live);
        var (queue, domain, entity) = await QueueAsync(live);
        var (ta, _) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var first = await InsertAsync(ta, $"{domain}.{entity}.created", now);
        var second = await InsertAsync(ta, $"{domain}.{entity}.created", now.AddMilliseconds(5));
        var publisher = new SwitchablePublisher(deadPublisher, livePublisher);
        var logger = new ListLogger();
        var relay = NewRelay(publisher, logger);

        Assert.Equal(TimeSpan.Zero, relay.Backoff);
        var seen = new List<double>();
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(0, await relay.RelayOnceAsync(Ct));
            seen.Add(relay.Backoff.TotalSeconds);
        }

        Assert.Equal(new double[] { 1, 2, 4, 8, 16, 32, 60, 60 }, seen);
        Assert.Equal((null, 0), await StateAsync(first));
        Assert.Equal((null, 0), await StateAsync(second));
        Assert.Equal(8, logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("Broker unavailable")));

        publisher.BrokerUp = true;
        Assert.Equal(2, await relay.RelayOnceAsync(Ct));
        Assert.Equal(TimeSpan.Zero, relay.Backoff);
        Assert.NotNull((await StateAsync(first)).DispatchedAt);
        Assert.NotNull((await StateAsync(second)).DispatchedAt);
        await using var ch = await (await live.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        Assert.Equal(2, (await ConsumeAsync(ch, queue, 2)).Count);
    }

    [Fact]
    public async Task Two_relays_in_parallel_publish_each_message_once()
    {
        await DrainAsync();
        await using var c1 = NewConnection();
        await using var c2 = NewConnection();
        await using var p1 = new EventPublisher(c1);
        await using var p2 = new EventPublisher(c2);
        var (queue, domain, entity) = await QueueAsync(c1);
        var (ta, tb) = await TwoTenantsAsync();
        var start = DateTime.UtcNow;
        var ids = new List<Guid>();
        for (var i = 0; i < 200; i++)
            ids.Add(await InsertAsync(i % 2 == 0 ? ta : tb, $"{domain}.{entity}.created", start.AddMilliseconds(i)));

        var options = new OutboxRelayOptions { BatchSize = 20 };
        async Task Loop(OutboxRelay relay)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(60))
            {
                var remaining = (int)(await Db.ScalarAsync(platform.Sql.RelayConnectionString,
                    "SELECT COUNT(*) FROM platform.OutboxMessage WHERE DispatchedAt IS NULL"))!;
                if (remaining == 0) return;
                await relay.RelayOnceAsync(Ct);
            }
        }

        await Task.WhenAll(Task.Run(() => Loop(NewRelay(p1, options: options))), Task.Run(() => Loop(NewRelay(p2, options: options))));

        await using var ch = await (await c1.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var events = await ConsumeAsync(ch, queue, 200);
        await Task.Delay(300);
        events.AddRange(await ConsumeAsync(ch, queue, 1, TimeSpan.FromMilliseconds(300))); // any duplicate shows up here
        Assert.Equal(200, events.Count);
        Assert.Equal(200, events.Select(e => e.MessageId).Distinct().Count());
        Assert.Equal(ids.Order(), events.Select(e => e.MessageId).Order());
    }

    [Fact]
    public async Task Crash_after_publish_redelivers_same_message_id()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        var (queue, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var id = await InsertAsync(ta, $"{domain}.{entity}.created", DateTime.UtcNow);

        var crashing = NewRelay(publisher);
        crashing.AfterPublishBeforeCommit = _ => throw new InvalidOperationException("simulated crash");
        await Assert.ThrowsAsync<InvalidOperationException>(() => crashing.RelayOnceAsync(Ct));
        Assert.Equal((null, 0), await StateAsync(id)); // rolled back: still pending, no attempt counted

        Assert.Equal(1, await NewRelay(publisher).RelayOnceAsync(Ct));

        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var events = await ConsumeAsync(ch, queue, 2);
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(id, e.MessageId));
        Assert.NotNull((await StateAsync(id)).DispatchedAt);
    }

    /// <summary>
    /// Plan 4 Task 15 (carried requirement 2): a failure raised while the host is stopping (in production a SqlException 3980, "batch aborted",
    /// when the stop cancels the running command) is a clean stop, logged below Warning, never at Error; the row stays pending for the next
    /// relay. The same failure while running is still an Error.
    /// </summary>
    [Fact]
    public async Task Failure_while_stopping_is_a_clean_stop_not_an_error()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        var (_, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var id = await InsertAsync(ta, $"{domain}.{entity}.created", DateTime.UtcNow);

        var logger = new ListLogger();
        var relay = NewRelay(publisher, logger, new OutboxRelayOptions { PollInterval = TimeSpan.FromMilliseconds(50) });
        Task? stopping = null;
        relay.AfterPublishBeforeCommit = _ =>
        {
            // The host stops while this batch runs (StopAsync cancels the stopping token at once), and the batch then fails.
            stopping ??= relay.StopAsync(CancellationToken.None);
            throw new InvalidOperationException("simulated failure during shutdown");
        };
        await relay.StartAsync(Ct);
        var deadline = Stopwatch.StartNew();
        while (stopping is null && deadline.Elapsed < TimeSpan.FromSeconds(20))
            await Task.Delay(20);
        Assert.NotNull(stopping);
        await stopping.WaitAsync(TimeSpan.FromSeconds(15));

        lock (logger.Entries)
        {
            Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
            Assert.Contains(logger.Entries, e => e.Level is LogLevel.Information or LogLevel.Debug && e.Message.Contains("stopping", StringComparison.OrdinalIgnoreCase)
                && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        }
        Assert.Equal((null, 0), await StateAsync(id));

        // While running, the same failure is an Error.
        var running = new ListLogger();
        var failing = NewRelay(publisher, running, new OutboxRelayOptions { PollInterval = TimeSpan.FromMilliseconds(50) });
        failing.AfterPublishBeforeCommit = _ => throw new InvalidOperationException("simulated failure");
        await failing.StartAsync(Ct);
        deadline.Restart();
        while (deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            lock (running.Entries)
                if (running.Entries.Any(e => e.Level == LogLevel.Error)) break;
            await Task.Delay(20);
        }

        await failing.StopAsync(Ct);
        lock (running.Entries)
            Assert.Contains(running.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));
        await DrainAsync();
    }

    [Fact]
    public async Task Poisoned_message_stops_being_selected()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using (var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await Topology.DeclareAsync(ch, Ct);
        var (queue, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var options = new OutboxRelayOptions();
        // Genuinely unpublishable (its routing key names no domain exchange) and one step from MaxAttempts; a good message sits
        // behind it. (A key nobody is bound to is NOT poison: it goes to dp.unrouted, ruling R19.)
        var poisonKey = $"nodomain{entity}.lead.created";
        var poison = await InsertAsync(ta, poisonKey, now, attempts: options.MaxAttempts - 1);
        var good = await InsertAsync(ta, $"{domain}.{entity}.created", now.AddMilliseconds(5));
        var logger = new ListLogger();
        var relay = NewRelay(publisher, logger, options);

        Assert.Equal(1, await relay.RelayOnceAsync(Ct)); // message-specific failure does not block the later row

        Assert.Equal((null, options.MaxAttempts), await StateAsync(poison));
        Assert.NotNull((await StateAsync(good)).DispatchedAt);
        var poisoned = logger.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("OutboxMessagePoisoned")).ToList();
        var mine = Assert.Single(poisoned, e => e.Message.Contains(poison.ToString()));
        Assert.Contains(ta.ToString(), mine.Message);
        Assert.Contains(poisonKey, mine.Message);

        Assert.Equal(0, await relay.RelayOnceAsync(Ct));
        Assert.Equal((null, options.MaxAttempts), await StateAsync(poison));
        Assert.Single(logger.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(poison.ToString()));
    }

    private async Task<long> UndispatchedIndexRowsAsync()
    {
        // Rows physically present in the filtered index (RLS does not apply to catalog views).
        var rows = await Db.QueryAsync(platform.Sql.AdminConnectionString, """
            SELECT SUM(ps.row_count)
            FROM sys.indexes i
            JOIN sys.dm_db_partition_stats ps ON ps.object_id = i.object_id AND ps.index_id = i.index_id
            WHERE i.object_id = OBJECT_ID(N'platform.OutboxMessage') AND i.name = N'IX_Outbox_Undispatched'
            """);
        return Convert.ToInt64(rows.Single()[0]);
    }

    [Fact]
    public async Task Poisoned_row_leaves_the_undispatched_index()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        var (ta, _) = await TwoTenantsAsync();
        var options = new OutboxRelayOptions();
        var filter = (string)(await Db.ScalarAsync(platform.Sql.AdminConnectionString,
            "SELECT filter_definition FROM sys.indexes WHERE object_id = OBJECT_ID(N'platform.OutboxMessage') AND name = N'IX_Outbox_Undispatched'"))!;
        Assert.Contains("PoisonedAt", filter);

        Assert.Equal(0, await UndispatchedIndexRowsAsync());
        var poison = await InsertAsync(ta, $"nodomain{Guid.NewGuid():N}.lead.created", DateTime.UtcNow, attempts: options.MaxAttempts - 1);
        Assert.Equal(1, await UndispatchedIndexRowsAsync());

        Assert.Equal(0, await NewRelay(publisher, options: options).RelayOnceAsync(Ct));

        Assert.Equal(0, await UndispatchedIndexRowsAsync());
        var rows = await Db.QueryAsync(platform.Sql.RelayConnectionString,
            "SELECT PoisonedAt, DispatchedAt, Attempts FROM platform.OutboxMessage WHERE Id = @id", ("@id", poison));
        Assert.NotNull(rows.Single()[0]);
        Assert.Null(rows.Single()[1]);
        Assert.Equal(options.MaxAttempts, (int)rows.Single()[2]!);
        // A row below MaxAttempts is not poisoned.
        var other = await InsertAsync(ta, $"nodomain{Guid.NewGuid():N}.lead.created", DateTime.UtcNow);
        await NewRelay(publisher, options: options).RelayOnceAsync(Ct);
        var again = await Db.QueryAsync(platform.Sql.RelayConnectionString,
            "SELECT PoisonedAt, Attempts FROM platform.OutboxMessage WHERE Id = @id", ("@id", other));
        Assert.Null(again.Single()[0]);
        Assert.Equal(1, (int)again.Single()[1]!);
    }

    [Fact]
    public async Task Relay_login_can_set_only_dispatch_columns()
    {
        var (ta, _) = await TwoTenantsAsync();
        var id = await InsertAsync(ta, "crm.lead.created", DateTime.UtcNow);

        var updatable = (await Db.QueryAsync(platform.Sql.RelayConnectionString, """
            SELECT c.name FROM sys.columns c
            WHERE c.object_id = OBJECT_ID(N'platform.OutboxMessage')
              AND HAS_PERMS_BY_NAME(N'platform.OutboxMessage', N'OBJECT', N'UPDATE', c.name, N'COLUMN') = 1
            """)).Select(r => (string)r[0]!).Order().ToArray();
        Assert.Equal(new[] { "Attempts", "DispatchedAt", "PoisonedAt" }, updatable);

        await using var conn = await Db.OpenAsync(platform.Sql.RelayConnectionString);
        foreach (var column in new[] { "PayloadJson", "TenantId", "RoutingKey", "OccurredAt" })
        {
            var denied = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                Db.ExecAsync(conn, $"UPDATE platform.OutboxMessage SET [{column}] = [{column}] WHERE Id = @i", ("@i", id)));
            Assert.Equal(230, denied.Number);
        }

        Assert.Equal(1, await Db.ExecAsync(conn,
            "UPDATE platform.OutboxMessage SET PoisonedAt = SYSUTCDATETIME(), Attempts = Attempts + 1, DispatchedAt = NULL WHERE Id = @i", ("@i", id)));
        await DrainAsync();
    }

    [Fact]
    public async Task Event_nobody_listens_to_is_marked_dispatched_and_lands_in_unrouted()
    {
        // Ruling R19: no binding for this key; it must count as dispatched on the first poll, never as an attempt.
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using (var setup = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await Topology.DeclareAsync(setup, Ct);
        var (ta, _) = await TwoTenantsAsync();
        var id = await InsertAsync(ta, $"crm.nobodylistens{Guid.NewGuid():N}.created", DateTime.UtcNow);
        var logger = new ListLogger();

        Assert.Equal(1, await NewRelay(publisher, logger).RelayOnceAsync(Ct));

        var (dispatchedAt, attempts) = await StateAsync(id);
        Assert.NotNull(dispatchedAt);
        Assert.Equal(0, attempts);
        Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var got = await TopologyAndPublisherTests.FindInUnroutedAsync(ch, id.ToString());
        Assert.Equal(id, JsonSerializer.Deserialize<IntegrationEvent>(got.Body.Span, IntegrationEvent.JsonOptions)!.MessageId);
    }

    private sealed class FlakyPublisher(EventPublisher inner, Func<IntegrationEvent, Exception?> fault) : IEventPublisher, IBrokerProbe
    {
        public Task PublishAsync(IntegrationEvent e, CancellationToken ct) =>
            fault(e) is { } ex ? throw ex : inner.PublishAsync(e, ct);

        public Task<bool> IsHealthyAsync(string exchange, CancellationToken ct) => inner.IsHealthyAsync(exchange, ct);
    }

    [Fact]
    public async Task Broker_typed_failure_with_healthy_broker_counts_an_attempt_and_the_batch_continues()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var real = new EventPublisher(connection);
        var (queue, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var bad = await InsertAsync(ta, $"{domain}.{entity}.created", now);
        var good = await InsertAsync(ta, $"{domain}.{entity}.created", now.AddMilliseconds(5));
        var publisher = new FlakyPublisher(real, e => e.MessageId == bad ? new PublishNotConfirmedException("too large") : null);
        var relay = NewRelay(publisher);

        Assert.Equal(1, await relay.RelayOnceAsync(Ct));

        Assert.Equal((null, 1), await StateAsync(bad));
        Assert.NotNull((await StateAsync(good)).DispatchedAt);
        Assert.Equal(TimeSpan.Zero, relay.Backoff);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        Assert.Equal(good, Assert.Single(await ConsumeAsync(ch, queue, 1)).MessageId);
    }

    [Fact]
    public async Task Cancellation_mid_batch_commits_the_rows_already_confirmed()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var real = new EventPublisher(connection);
        var (_, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var first = await InsertAsync(ta, $"{domain}.{entity}.created", now);
        var second = await InsertAsync(ta, $"{domain}.{entity}.created", now.AddMilliseconds(5));
        using var cts = new CancellationTokenSource();
        var publisher = new FlakyPublisher(real, e =>
        {
            if (e.MessageId != second) return null;
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewRelay(publisher).RelayOnceAsync(cts.Token));

        Assert.NotNull((await StateAsync(first)).DispatchedAt);
        Assert.Equal((null, 0), await StateAsync(second));
    }

    [Fact]
    public async Task Cancellation_during_the_broker_probe_commits_the_rows_already_confirmed()
    {
        // Task 8 minor: a broker-typed failure starts the probe; shutdown cancels it (probe = "down", batch stops). The commit that
        // follows must not use the cancelled token, or the first row's confirmed publish is rolled back and sent again.
        await DrainAsync();
        await using var connection = NewConnection();
        await using var real = new EventPublisher(connection);
        var (_, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var now = DateTime.UtcNow;
        var first = await InsertAsync(ta, $"{domain}.{entity}.created", now);
        var second = await InsertAsync(ta, $"{domain}.{entity}.created", now.AddMilliseconds(5));
        using var cts = new CancellationTokenSource();
        var publisher = new FlakyPublisher(real, e =>
        {
            if (e.MessageId != second) return null;
            cts.Cancel();
            return new PublishNotConfirmedException("connection lost");
        });

        try { await NewRelay(publisher).RelayOnceAsync(cts.Token); }
        catch (OperationCanceledException) { /* shutting down */ }

        Assert.NotNull((await StateAsync(first)).DispatchedAt);
        Assert.Equal((null, 0), await StateAsync(second));
    }

    [Fact]
    public async Task Selecting_a_batch_from_a_large_backlog_takes_no_table_level_lock()
    {
        await DrainAsync();
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        var (_, domain, entity) = await QueueAsync(connection);
        var (ta, _) = await TwoTenantsAsync();
        var start = DateTime.UtcNow.AddHours(-1);
        const int backlog = 6500;
        try
        {
            await using (var conn = await Db.OpenAsync(platform.Sql.AdminConnectionString, ta))
                await Db.ExecAsync(conn, """
                    INSERT platform.OutboxMessage (Id, TenantId, Type, RoutingKey, CorrelationId, PayloadJson, OccurredAt, Attempts, CreatedAt, UpdatedAt)
                    SELECT TOP (@n) NEWID(), @t, @rk, @rk, NEWID(), N'{"n":1}',
                           DATEADD(MILLISECOND, ROW_NUMBER() OVER (ORDER BY (SELECT 1)) * 3, @s), 0, SYSUTCDATETIME(), SYSUTCDATETIME()
                    FROM sys.all_objects a CROSS JOIN sys.all_objects b
                    """, ("@n", backlog), ("@t", ta), ("@rk", $"{domain}.{entity}.created"), ("@s", start));

            var relayLogin = new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(platform.Sql.RelayConnectionString).UserID;
            int tableLocks = -1, rowLocks = -1;
            var relay = NewRelay(publisher);
            relay.AfterPublishBeforeCommit = async _ =>
            {
                if (tableLocks >= 0) return;
                const string lockSql = """
                    SELECT COUNT(*) FROM sys.dm_tran_locks l
                    JOIN sys.dm_exec_sessions s ON s.session_id = l.request_session_id
                    WHERE s.login_name = @login AND l.resource_database_id = DB_ID() AND {0}
                    """;
                tableLocks = (int)(await Db.ScalarAsync(platform.Sql.AdminConnectionString,
                    string.Format(lockSql, "l.resource_type = 'OBJECT' AND l.request_mode IN ('S','X','U','SIX') AND l.resource_associated_entity_id = OBJECT_ID('platform.OutboxMessage')"),
                    ("@login", relayLogin!)))!;
                rowLocks = (int)(await Db.ScalarAsync(platform.Sql.AdminConnectionString,
                    string.Format(lockSql, "l.resource_type IN ('KEY','RID') AND l.request_mode = 'U'"), ("@login", relayLogin!)))!;
            };

            Assert.Equal(100, await relay.RelayOnceAsync(Ct));

            Assert.True(rowLocks > 0, "positive control: the relay's transaction should hold row U locks");
            Assert.Equal(0, tableLocks);
        }
        finally
        {
            await using var conn = await Db.OpenAsync(platform.Sql.AdminConnectionString, ta);
            await Db.ExecAsync(conn, "DELETE platform.OutboxMessage WHERE TenantId = @t", ("@t", ta));
        }
    }

    /// <summary>A logger that keeps the rendered message and whether an exception object was attached.</summary>
    private sealed class ExceptionLogger : ILogger<OutboxRelay>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }

    private sealed class ThrowingPublisher(Exception error, bool healthy) : IEventPublisher, IBrokerProbe
    {
        public Task PublishAsync(IntegrationEvent e, CancellationToken ct) => throw error;
        public Task<bool> IsHealthyAsync(string exchange, CancellationToken ct) => Task.FromResult(healthy);
    }

    /// <summary>
    /// Final review: the relay never logs an exception object or message (a serialiser or broker error can quote payload bytes); it
    /// logs the exception type chain and the outbox row id.
    /// </summary>
    [Theory]
    [InlineData("argument", true)]
    [InlineData("broker-healthy", true)]
    [InlineData("broker-down", false)]
    public async Task Relay_logs_exception_types_never_messages(string kind, bool healthy)
    {
        await DrainAsync();
        var (ta, _) = await TwoTenantsAsync();
        var id = await InsertAsync(ta, "crm.leak.created", DateTime.UtcNow);
        const string marker = "leaky.payload@pii.example";
        Exception error = kind == "argument"
            ? new ArgumentException("bad " + marker, new FormatException("inner " + marker))
            : new InvalidOperationException("broker said " + marker);
        var logger = new ExceptionLogger();

        await new OutboxRelay(new ThrowingPublisher(error, healthy), platform.Sql.RelayConnectionString, new OutboxRelayOptions(), logger).RelayOnceAsync(Ct);

        var entry = Assert.Single(logger.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Null(entry.Exception);
        Assert.DoesNotContain(marker, entry.Message, StringComparison.Ordinal);
        Assert.Contains(id.ToString(), entry.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(error.GetType().Name, entry.Message, StringComparison.Ordinal);
        if (kind == "argument")
            Assert.Contains("ArgumentException > FormatException", entry.Message, StringComparison.Ordinal);
        Assert.All(logger.Entries, e => Assert.Null(e.Exception));
    }
}
