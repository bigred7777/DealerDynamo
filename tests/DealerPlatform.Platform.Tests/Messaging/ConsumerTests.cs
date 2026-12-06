using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Messaging;
using DealerPlatform.Messaging.Consumers;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace DealerPlatform.Platform.Tests.Messaging;

[Collection("platform")]
public class ConsumerTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private sealed class TestHandler(string name, string entity, Func<IntegrationEvent, PlatformDbContext, CancellationToken, Task> handle, string[]? bindings = null)
        : IIntegrationEventHandler
    {
        public string Name { get; } = name;
        public IReadOnlyList<string> Bindings { get; } = bindings ?? [$"crm:crm.{entity}.*"];
        public Task HandleAsync(IntegrationEvent e, PlatformDbContext db, CancellationToken ct) => handle(e, db, ct);
    }

    private sealed class ListLogger : ILogger<ConsumerHost>
    {
        public ConcurrentQueue<string> Entries { get; } = new();
        public ConcurrentQueue<(LogLevel Level, string Message)> Levelled { get; } = new();
        /// <summary>Every exception OBJECT handed to the logger: a sink would print its message and stack.</summary>
        public ConcurrentQueue<Exception> Exceptions { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        // The exception too (as a sink would print it), so tests can check what it would leak.
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var text = exception is null ? formatter(state, exception) : formatter(state, exception) + " | " + exception;
            Entries.Enqueue(text);
            Levelled.Enqueue((logLevel, text));
            if (exception is not null) Exceptions.Enqueue(exception);
        }
    }

    private sealed class Running(ConsumerHost host, RabbitMqConnection connection, ServiceProvider services, EventPublisher publisher, ListLogger logger)
        : IAsyncDisposable
    {
        public ListLogger Logger => logger;
        public RabbitMqConnection Connection => connection;
        public EventPublisher Publisher => publisher;

        public async ValueTask DisposeAsync()
        {
            await host.StopAsync(Ct);
            host.Dispose();
            await publisher.DisposeAsync();
            await services.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private static string Unique() => Guid.NewGuid().ToString("N")[..10];

    private Task<Running> StartAsync(TestHandler handler, ushort prefetch = 16, int retries = 3, Func<string>? connectionString = null,
        TimeProvider? time = null, TimeSpan? maxTransientAge = null) =>
        StartManyAsync([handler], prefetch, retries, connectionString, time, maxTransientAge);

    /// <summary>
    /// Starts a consumer host and returns once every handler in <paramref name="running"/> (default: all) has a live consumer, so a
    /// test that then breaks the topology exercises the restart path, not a race with the host's own startup.
    /// </summary>
    private async Task<Running> StartManyAsync(IReadOnlyList<TestHandler> handlers, ushort prefetch = 16, int retries = 3, Func<string>? connectionString = null,
        TimeProvider? time = null, TimeSpan? maxTransientAge = null, IReadOnlyList<TestHandler>? running = null)
    {
        var connection = new RabbitMqConnection(new RabbitMqOptions { Uri = platform.Rabbit.AmqpUri, ClientName = "consumer-test-" + Unique() });
        await using (var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await Topology.DeclareAsync(ch, Ct);

        var services = new ServiceCollection();
        services.AddScoped<MessageTenantContext>();
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddScoped<ICorrelationContext>(sp => sp.GetRequiredService<MessageTenantContext>());
        services.AddDbContext<PlatformDbContext>(o => o.UseSqlServer(connectionString?.Invoke() ?? platform.Sql.AppConnectionString));
        var provider = services.BuildServiceProvider();

        var logger = new ListLogger();
        var options = new ConsumerOptions
        {
            Prefetch = prefetch,
            RetryDelays = Enumerable.Range(0, retries).Select(_ => TimeSpan.FromMilliseconds(100)).ToList(),
        };
        if (maxTransientAge is { } age) options.MaxTransientAge = age;
        var host = new ConsumerHost(connection, provider.GetRequiredService<IServiceScopeFactory>(), handlers, options, logger, time ?? TimeProvider.System);
        await host.StartAsync(Ct);
        // A queue existing is not enough: the host declares every queue before it subscribes to any of them.
        foreach (var handler in running ?? handlers) await WaitForConsumerAsync(connection, "dp." + handler.Name);
        return new Running(host, connection, provider, new EventPublisher(connection), logger);
    }

    /// <summary>Waits until <paramref name="queue"/> exists and has a consumer (the consumer host declares and binds it first).</summary>
    private static async Task WaitForConsumerAsync(RabbitMqConnection connection, string queue)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
                if ((await ch.QueueDeclarePassiveAsync(queue, Ct)).ConsumerCount > 0) return;
            }
            catch (Exception ex) when (ex is RabbitMQ.Client.Exceptions.OperationInterruptedException or RabbitMQ.Client.Exceptions.AlreadyClosedException) { }
            Assert.True(sw.Elapsed < Wait, $"{queue} never got a consumer back");
            await Task.Delay(50);
        }
    }

    private static IntegrationEvent Event(Guid tenant, string entity, Guid? messageId = null) =>
        new(messageId ?? Guid.NewGuid(), "test", $"crm.{entity}.created", tenant, null, Guid.NewGuid(), DateTime.UtcNow,
            JsonDocument.Parse("{}").RootElement.Clone());

    private static async Task<bool> PollAsync(Func<Task<bool>> condition)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < Wait)
        {
            if (await condition()) return true;
            await Task.Delay(50);
        }
        return false;
    }

    private async Task<int> InboxCountAsync(Guid tenant, Guid messageId, string consumer)
    {
        await using var conn = await Db.OpenAsync(platform.Sql.AdminConnectionString, tenant);
        return (int)(await Db.ScalarAsync(conn,
            "SELECT COUNT(*) FROM platform.InboxMessage WHERE MessageId = @m AND Consumer = @c", ("@m", messageId), ("@c", consumer)))!;
    }

    private async Task<(Guid Tenant, int Customers)> TenantWithCustomersAsync(int customers)
    {
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Consumer " + Unique());
        await using var db = TenantScope.Create(platform.Sql, t);
        for (var i = 0; i < customers; i++)
            db.Add(new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = "C" + i, LastName = "Test" });
        await db.SaveChangesAsync();
        return (t, customers);
    }

    private async Task<long> CountAsync(Running r, string queue)
    {
        await using var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        return (await ch.QueueDeclarePassiveAsync(queue, Ct)).MessageCount;
    }

    [Fact]
    public async Task Handler_sees_only_the_message_tenants_rows()
    {
        var entity = "e" + Unique();
        var (ta, na) = await TenantWithCustomersAsync(2);
        var (tb, nb) = await TenantWithCustomersAsync(5);
        var seen = new ConcurrentDictionary<Guid, int>();
        var handler = new TestHandler("h" + Unique(), entity, async (e, db, ct) =>
            seen[e.TenantId] = await db.Set<Customer>().CountAsync(ct));
        await using var r = await StartAsync(handler, prefetch: 1);

        var ea = Event(ta, entity);
        var eb = Event(tb, entity);
        await r.Publisher.PublishAsync(ea, Ct);
        await r.Publisher.PublishAsync(eb, Ct);

        Assert.True(await PollAsync(() => Task.FromResult(seen.Count == 2)));
        Assert.Equal(na, seen[ta]);
        Assert.Equal(nb, seen[tb]);
    }

    [Fact]
    public async Task Duplicate_message_id_is_handled_once()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Dup " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        await using var r = await StartAsync(handler);

        var first = Event(t, entity);
        await r.Publisher.PublishAsync(first, Ct);
        await r.Publisher.PublishAsync(first, Ct);
        var marker = Event(t, entity);
        await r.Publisher.PublishAsync(marker, Ct);

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, marker.MessageId, handler.Name) == 1));
        await Task.Delay(300);
        Assert.Equal(2, calls); // first once + marker once
        Assert.Equal(1, await InboxCountAsync(t, first.MessageId, handler.Name));
        Assert.True(await PollAsync(async () => await CountAsync(r, "dp." + handler.Name) == 0));
    }

    [Fact]
    public async Task Failing_handler_retries_then_succeeds()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Retry " + Unique());
        var calls = 0;
        var effects = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 2) throw new InvalidOperationException("boom");
            Interlocked.Increment(ref effects);
            return Task.CompletedTask;
        });
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        Assert.Equal(3, calls);
        Assert.Equal(1, effects);
        Assert.Equal(0, await CountAsync(r, $"dp.{handler.Name}.parking"));
    }

    [Fact]
    public async Task Always_failing_handler_ends_in_parking_queue_after_three_retries()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Park " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new InvalidOperationException("always");
        });
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        var parking = $"dp.{handler.Name}.parking";
        Assert.True(await PollAsync(async () => await CountAsync(r, parking) == 1));
        Assert.Equal(4, calls); // original + 3 retries
        Assert.Equal(0, await InboxCountAsync(t, e.MessageId, handler.Name));
        Assert.Contains(r.Logger.Entries, m => m.Contains("MessageParked") && m.Contains(e.MessageId.ToString()));

        await using var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var parked = await ch.BasicGetAsync(parking, autoAck: true, Ct);
        Assert.NotNull(parked);
        Assert.Equal(e.MessageId.ToString(), parked.BasicProperties.MessageId); // properties preserved
        Assert.Equal(e.MessageId, JsonSerializer.Deserialize<IntegrationEvent>(parked.Body.Span, IntegrationEvent.JsonOptions)!.MessageId);
    }

    [Fact]
    public async Task Handler_failure_logs_the_error_type_and_sql_number_never_the_message()
    {
        // M4: SQL error messages can carry key values (an email, a VIN); logs get the type and SqlException.Number only.
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "LogData " + Unique());
        var handler = new TestHandler("h" + Unique(), entity, async (_, db, ct) =>
            await db.Database.ExecuteSqlRawAsync("THROW 50123, N'Duplicate key (pat@example.test, 1HGCM82633A004352)', 1;", ct));
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("MessageParked") && m.Contains(e.MessageId.ToString())))));
        var failures = r.Logger.Entries.Where(m => m.Contains("failed message", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(failures);
        Assert.All(failures, m => Assert.Contains("SqlException", m, StringComparison.Ordinal));
        Assert.All(failures, m => Assert.Contains("50123", m, StringComparison.Ordinal));
        Assert.DoesNotContain(r.Logger.Entries, m => m.Contains("pat@example.test", StringComparison.Ordinal) || m.Contains("1HGCM82633A004352", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Handler_failure_rolls_back_its_db_writes()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Rollback " + Unique());
        var marker = "Rb" + Unique();
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, async (_, db, ct) =>
        {
            db.Add(new Customer { TenantId = t, Type = CustomerType.Individual, FirstName = marker, LastName = "X" });
            await db.SaveChangesAsync(ct);
            if (Interlocked.Increment(ref calls) <= 4) throw new InvalidOperationException("after write");
        });
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(async () => await CountAsync(r, $"dp.{handler.Name}.parking") == 1));
        await using var db2 = TenantScope.Create(platform.Sql, t);
        Assert.Equal(0, await db2.Set<Customer>().CountAsync(c => c.FirstName == marker));
        Assert.Equal(0, await InboxCountAsync(t, e.MessageId, handler.Name));
    }

    [Fact]
    public async Task Message_without_tenant_header_is_parked()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "NoHeader " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
        {
            await ch.BasicPublishAsync("crm", e.RoutingKey, mandatory: true,
                new BasicProperties { MessageId = e.MessageId.ToString(), Persistent = true },
                JsonSerializer.SerializeToUtf8Bytes(e, IntegrationEvent.JsonOptions), Ct);
        }

        Assert.True(await PollAsync(async () => await CountAsync(r, $"dp.{handler.Name}.parking") == 1));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Unreachable_database_retries_the_message_instead_of_leaving_it_unacked()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "DbDown " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) => { Interlocked.Increment(ref calls); return Task.CompletedTask; });
        var down = "Server=127.0.0.1,1;Database=x;User Id=a;Password=b;Connect Timeout=2;ConnectRetryCount=0;TrustServerCertificate=true";
        var current = down;
        await using var r = await StartAsync(handler, connectionString: () => current);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("Transient failure")))));
        Assert.Equal(0, calls);
        current = platform.Sql.AppConnectionString;

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        Assert.Equal(1, calls);
        Assert.Equal(0, await CountAsync(r, $"dp.{handler.Name}.parking"));
        Assert.DoesNotContain(r.Logger.Entries, m => m.Contains("MessageParked"));
    }

    [Fact]
    public async Task Transient_failures_do_not_consume_retries()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Transient " + Unique());
        var calls = 0;
        var effects = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 5) throw new TimeoutException("simulated");
            Interlocked.Increment(ref effects);
            return Task.CompletedTask;
        });
        await using var r = await StartAsync(handler, retries: 3);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        Assert.Equal(6, calls);
        Assert.Equal(1, effects);
        Assert.Equal(0, await CountAsync(r, $"dp.{handler.Name}.parking"));
        Assert.DoesNotContain(r.Logger.Entries, m => m.Contains("MessageParked"));
    }

    [Fact]
    public async Task Transient_failure_older_than_max_age_is_parked()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "TransientAge " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            throw new TimeoutException("simulated");
        });
        var clock = new ShiftableTimeProvider();
        var cycles = 0L;
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "dp.consumer.transient_cycles") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "consumer" && (string?)tag.Value == handler.Name) Interlocked.Add(ref cycles, value);
        });
        listener.Start();
        await using var r = await StartAsync(handler, retries: 3, time: clock, maxTransientAge: TimeSpan.FromHours(24));

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(() => Task.FromResult(Volatile.Read(ref calls) >= 3)));
        Assert.Equal(0, await CountAsync(r, $"dp.{handler.Name}.parking"));
        Assert.True(Interlocked.Read(ref cycles) >= 2, "each transient republish counts one cycle");

        clock.Advance(TimeSpan.FromHours(25));

        Assert.True(await PollAsync(async () => await CountAsync(r, $"dp.{handler.Name}.parking") == 1));
        await using var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        var parked = await ch.BasicGetAsync($"dp.{handler.Name}.parking", autoAck: true, Ct);
        Assert.NotNull(parked);
        Assert.Equal("transient-timeout", System.Text.Encoding.UTF8.GetString((byte[])parked.BasicProperties.Headers![ConsumerHost.ParkedReasonHeader]!));
        Assert.True(parked.BasicProperties.Headers.ContainsKey(ConsumerHost.TransientFirstSeenHeader));
        Assert.Contains(r.Logger.Levelled, m => m.Level == LogLevel.Error && m.Message.Contains("MessageParked") && m.Message.Contains("transient-timeout"));
        var callsAtPark = Volatile.Read(ref calls);
        await Task.Delay(500);
        Assert.Equal(callsAtPark, Volatile.Read(ref calls)); // parked: no further deliveries
        Assert.Equal(0, await InboxCountAsync(t, e.MessageId, handler.Name));
    }

    [Fact]
    public async Task Every_tenth_transient_cycle_logs_at_error()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "TransientTen " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 10) throw new TimeoutException("simulated");
            return Task.CompletedTask;
        });
        await using var r = await StartAsync(handler, retries: 1);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        var transient = r.Logger.Levelled.Where(m => m.Message.Contains("Transient failure")).ToList();
        Assert.Equal(10, transient.Count);
        Assert.Equal(1, transient.Count(m => m.Level == LogLevel.Error));
        Assert.Equal(LogLevel.Error, transient[9].Level);
    }

    [Fact]
    public async Task Consumer_logs_never_include_exception_messages()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "NoExLogs " + Unique());
        var exchange = "tmp-" + Unique();
        var connection0 = new RabbitMqConnection(new RabbitMqOptions { Uri = platform.Rabbit.AmqpUri, ClientName = "x-" + Unique() });
        await using (var ch = await (await connection0.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, cancellationToken: Ct);
        var a = new TestHandler("a" + Unique(), entity, (_, _, _) => Task.CompletedTask, [$"{exchange}:#"]);
        var calls = 0;
        var b = new TestHandler("b" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 1) throw new InvalidOperationException("secret-key-value-pat@example.test");
            return Task.CompletedTask;
        });
        await using var r = await StartManyAsync([a, b]);

        // Site 1: could not settle (B's first retry queue is gone, so the failed message's republish is returned).
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.QueueDeleteAsync($"dp.{b.Name}.retry.1.100", cancellationToken: Ct);
        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("could not settle")))));

        // Site 2: could not restart (A's binding points at an exchange that is gone).
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
        {
            await ch.ExchangeDeleteAsync(exchange, cancellationToken: Ct);
            await ch.QueueDeleteAsync("dp." + a.Name, cancellationToken: Ct);
        }
        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("could not restart") && m.Contains(a.Name)))));

        // Site 3: the host cannot start its consumers at all (no broker).
        var dead = new RabbitMqConnection(new RabbitMqOptions { Uri = "amqp://guest:guest@127.0.0.1:1/", ClientName = "dead-" + Unique() });
        var deadLogger = new ListLogger();
        using var services = new ServiceCollection().BuildServiceProvider();
        var deadHost = new ConsumerHost(dead, services.GetRequiredService<IServiceScopeFactory>(), [a], new ConsumerOptions(), deadLogger, TimeProvider.System);
        await deadHost.StartAsync(Ct);
        Assert.True(await PollAsync(() => Task.FromResult(deadLogger.Entries.Any(m => m.Contains("could not start its consumers")))));
        await deadHost.StopAsync(Ct);
        deadHost.Dispose();
        await dead.DisposeAsync();

        // No log call may carry the exception object: a sink prints its message (SQL and handler messages hold key values) and stack.
        Assert.Empty(r.Logger.Exceptions);
        Assert.Empty(deadLogger.Exceptions);
        Assert.DoesNotContain(r.Logger.Entries, m => m.Contains("secret-key-value", StringComparison.Ordinal));
        await connection0.DisposeAsync();
    }

    [Fact]
    public async Task Settle_failure_restarts_the_consumer_and_the_message_is_redelivered()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Settle " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 2) throw new InvalidOperationException("boom");
            return Task.CompletedTask;
        });
        await using var r = await StartAsync(handler);

        // Remove the first retry queue so the republish is returned as unroutable: the message cannot be settled.
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.QueueDeleteAsync($"dp.{handler.Name}.retry.1.100", cancellationToken: Ct);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        Assert.Contains(r.Logger.Entries, m => m.Contains("could not settle"));
        Assert.Equal(0, await CountAsync(r, $"dp.{handler.Name}.parking"));
    }

    [Fact]
    public async Task Consumer_resumes_after_its_queue_is_deleted()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "Cancelled " + Unique());
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) => Task.CompletedTask);
        await using var r = await StartAsync(handler);

        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.QueueDeleteAsync("dp." + handler.Name, cancellationToken: Ct);

        // Wait for the restarted consumer (it binds before it consumes): until then an event for this key would be accepted into
        // dp.unrouted (ruling R19) rather than refused, so a successful publish no longer proves the queue is back.
        await WaitForConsumerAsync(r.Connection, "dp." + handler.Name);
        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
    }

    [Fact]
    public async Task Negative_retry_count_header_is_treated_as_zero()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "NegCount " + Unique());
        var calls = 0;
        var handler = new TestHandler("h" + Unique(), entity, (_, _, _) =>
        {
            if (Interlocked.Increment(ref calls) <= 1) throw new InvalidOperationException("once");
            return Task.CompletedTask;
        });
        await using var r = await StartAsync(handler);

        var e = Event(t, entity);
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
        {
            await ch.BasicPublishAsync("crm", e.RoutingKey, mandatory: true,
                new BasicProperties
                {
                    MessageId = e.MessageId.ToString(), Persistent = true,
                    Headers = new Dictionary<string, object?> { ["x-tenant-id"] = t.ToString(), ["x-retry-count"] = -5 },
                },
                JsonSerializer.SerializeToUtf8Bytes(e, IntegrationEvent.JsonOptions), Ct);
        }

        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, handler.Name) == 1));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task One_handlers_failing_restart_does_not_block_another_handlers_restart()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "TwoHandlers " + Unique());
        var exchange = "tmp-" + Unique();
        var connection0 = new RabbitMqConnection(new RabbitMqOptions { Uri = platform.Rabbit.AmqpUri, ClientName = "x-" + Unique() });
        await using (var ch = await (await connection0.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, cancellationToken: Ct);
        var a = new TestHandler("a" + Unique(), entity, (_, _, _) => Task.CompletedTask, [$"{exchange}:#"]);
        var b = new TestHandler("b" + Unique(), entity, (_, _, _) => Task.CompletedTask);
        await using var r = await StartManyAsync([a, b]);

        // A can no longer restart: its binding points at an exchange that is gone.
        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
        {
            await ch.ExchangeDeleteAsync(exchange, cancellationToken: Ct);
            await ch.QueueDeleteAsync("dp." + a.Name, cancellationToken: Ct);
        }
        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("could not restart") && m.Contains(a.Name)))));

        await using (var ch = await (await r.Connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await ch.QueueDeleteAsync("dp." + b.Name, cancellationToken: Ct);

        var e = Event(t, entity);
        var sw = Stopwatch.StartNew();
        await WaitForConsumerAsync(r.Connection, "dp." + b.Name); // see Consumer_resumes_after_its_queue_is_deleted (ruling R19)
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, b.Name) == 1));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"B resumed after {sw.Elapsed}");
        await connection0.DisposeAsync();
    }

    [Fact]
    public async Task One_handler_that_cannot_start_does_not_keep_another_from_starting()
    {
        var entity = "e" + Unique();
        var (t, _) = await TestData.SeedTenantAsync(platform.Sql, "StartIsolation " + Unique());
        // A can never start: its binding names an exchange that does not exist.
        var a = new TestHandler("a" + Unique(), entity, (_, _, _) => Task.CompletedTask, [$"missing-{Unique()}:#"]);
        var b = new TestHandler("b" + Unique(), entity, (_, _, _) => Task.CompletedTask);
        // A is first, so a host that starts all-or-nothing in order never reaches B.
        await using var r = await StartManyAsync([a, b], running: [b]);

        var e = Event(t, entity);
        await r.Publisher.PublishAsync(e, Ct);
        Assert.True(await PollAsync(async () => await InboxCountAsync(t, e.MessageId, b.Name) == 1));
        Assert.True(await PollAsync(() => Task.FromResult(r.Logger.Entries.Any(m => m.Contains("could not start") && m.Contains(a.Name)))));
        Assert.DoesNotContain(r.Logger.Entries, m => m.Contains("could not start its consumers"));
        Assert.Empty(r.Logger.Exceptions);
    }

    [Theory]
    [InlineData(-1, 0, true)]
    [InlineData(40, 0, true)]
    [InlineData(10061, 0, true)]
    [InlineData(1205, 13, true)]
    [InlineData(0, 20, true)]
    [InlineData(121, 20, true)]
    [InlineData(258, 20, true)]
    [InlineData(0, 16, false)]
    [InlineData(121, 16, false)]
    [InlineData(258, 15, false)]
    [InlineData(2627, 14, false)]
    public void Sql_error_classification(int number, int errorClass, bool transient) =>
        Assert.Equal(transient, ConsumerHost.IsTransientSql(number, errorClass));
}
