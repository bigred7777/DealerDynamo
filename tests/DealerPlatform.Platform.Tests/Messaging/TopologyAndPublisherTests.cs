using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DealerPlatform.Messaging;
using DealerPlatform.Testing;
using RabbitMQ.Client;

namespace DealerPlatform.Platform.Tests.Messaging;

[Collection("platform")]
public class TopologyAndPublisherTests(PlatformFixture platform)
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private RabbitMqConnection NewConnection(string? clientName = null) =>
        new(new RabbitMqOptions { Uri = platform.Rabbit.AmqpUri, ClientName = clientName ?? "test-" + Guid.NewGuid().ToString("N") });

    private static IntegrationEvent NewEvent(string routingKey) => new(
        Guid.NewGuid(), routingKey, routingKey, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
        new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc),
        JsonDocument.Parse("""{"name":"Ada","score":7}""").RootElement.Clone());

    [Fact]
    public async Task Topology_declare_is_idempotent()
    {
        await using var connection = NewConnection();
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);

        await Topology.DeclareAsync(ch, Ct);
        await Topology.DeclareAsync(ch, Ct);

        foreach (var exchange in Topology.DomainExchanges.Append(Topology.RetryExchange).Append(Topology.ParkingExchange).Append(Topology.UnroutedExchange))
            await ch.ExchangeDeclarePassiveAsync(exchange, Ct);
        await ch.QueueDeclarePassiveAsync(Topology.UnroutedQueue, Ct);
        Assert.Equal(9, Topology.DomainExchanges.Count);

        var queue = "q-" + Guid.NewGuid().ToString("N");
        TimeSpan[] delays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5)];
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], delays, Ct);
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], delays, Ct);
        await ch.QueueDeclarePassiveAsync(queue, Ct);
        await ch.QueueDeclarePassiveAsync($"{queue}.retry.1.1000", Ct);
        await ch.QueueDeclarePassiveAsync($"{queue}.retry.2.5000", Ct);
        await ch.QueueDeclarePassiveAsync($"{queue}.parking", Ct);
    }

    [Fact]
    public async Task Retry_queue_dead_letters_back_to_the_main_queue_after_the_delay()
    {
        await using var connection = NewConnection();
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [TimeSpan.FromMilliseconds(300)], Ct);

        await ch.BasicPublishAsync(Topology.RetryExchange, $"{queue}.retry.1.300", Encoding.UTF8.GetBytes("again"), Ct);

        var result = await PollAsync(() => ch.BasicGetAsync(queue, autoAck: true, Ct));
        Assert.Equal("again", Encoding.UTF8.GetString(result.Body.ToArray()));
    }

    [Fact]
    public async Task Declaring_a_consumer_queue_with_changed_retry_delays_succeeds_and_routes_through_the_new_queue()
    {
        await using var connection = NewConnection();
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [TimeSpan.FromSeconds(30)], Ct);

        var changed = TimeSpan.FromMilliseconds(200);
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [changed], Ct);

        var retryQueue = Topology.RetryQueueName(queue, 1, changed);
        Assert.Equal($"{queue}.retry.1.200", retryQueue);
        await ch.BasicPublishAsync(Topology.RetryExchange, retryQueue, Encoding.UTF8.GetBytes("later"), Ct);
        var result = await PollAsync(() => ch.BasicGetAsync(queue, autoAck: true, Ct));
        Assert.Equal("later", Encoding.UTF8.GetString(result.Body.ToArray()));
    }

    [Theory]
    [InlineData("crm.lead")]
    [InlineData("crm.lead.received.extra")]
    [InlineData("nope.lead.received")]
    [InlineData("crm..received")]
    [InlineData("")]
    public async Task Invalid_routing_key_throws_ArgumentException_and_keeps_the_channel_usable(string routingKey)
    {
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [], Ct);

        await Assert.ThrowsAsync<ArgumentException>(() => publisher.PublishAsync(NewEvent(routingKey), Ct));

        await publisher.PublishAsync(NewEvent("crm.lead.received"), Ct);
    }

    [Fact]
    public async Task Published_event_arrives_with_envelope_and_properties()
    {
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [], Ct);

        var e = NewEvent("crm.lead.received");
        await publisher.PublishAsync(e, Ct);

        var got = await PollAsync(() => ch.BasicGetAsync(queue, autoAck: true, Ct));
        var back = JsonSerializer.Deserialize<IntegrationEvent>(got.Body.Span, IntegrationEvent.JsonOptions)!;
        Assert.Equal(e.MessageId, back.MessageId);
        Assert.Equal(e.Type, back.Type);
        Assert.Equal(e.RoutingKey, back.RoutingKey);
        Assert.Equal(e.TenantId, back.TenantId);
        Assert.Equal(e.RooftopId, back.RooftopId);
        Assert.Equal(e.CorrelationId, back.CorrelationId);
        Assert.Equal(e.OccurredAt, back.OccurredAt);
        Assert.Equal(e.Payload.GetRawText(), back.Payload.GetRawText());

        using var raw = JsonDocument.Parse(got.Body.ToArray());
        Assert.True(raw.RootElement.TryGetProperty("messageId", out _));
        Assert.True(raw.RootElement.TryGetProperty("tenantId", out _));

        var p = got.BasicProperties;
        Assert.Equal(e.MessageId.ToString(), p.MessageId);
        Assert.Equal(e.CorrelationId.ToString(), p.CorrelationId);
        Assert.Equal(e.Type, p.Type);
        Assert.Equal("application/json", p.ContentType);
        Assert.Equal(DeliveryModes.Persistent, p.DeliveryMode);
        Assert.Equal(e.TenantId.ToString(), Encoding.UTF8.GetString((byte[])p.Headers!["x-tenant-id"]!));
    }

    [Fact]
    public async Task Event_nobody_listens_to_is_accepted_through_the_alternate_exchange()
    {
        // Ruling R19: on a topic exchange "nobody subscribed yet" is normal. The domain exchange's alternate exchange routes the
        // event to dp.unrouted, so the mandatory publish is confirmed and NOT returned (no UnroutableMessageException).
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var e = NewEvent($"crm.nobody{Guid.NewGuid():N}.listens");

        await publisher.PublishAsync(e, Ct);

        var got = await FindInUnroutedAsync(ch, e.MessageId.ToString());
        Assert.Equal(e.RoutingKey, got.RoutingKey);
        Assert.Equal("crm", got.Exchange);
    }

    /// <summary>Takes messages off the shared dp.unrouted sink until the one with <paramref name="messageId"/> appears.</summary>
    internal static async Task<BasicGetResult> FindInUnroutedAsync(IChannel ch, string messageId)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            var r = await ch.BasicGetAsync(Topology.UnroutedQueue, autoAck: true, Ct);
            if (r is null) { await Task.Delay(100); continue; }
            if (r.BasicProperties.MessageId == messageId) return r;
        }
        throw new TimeoutException($"message {messageId} never reached {Topology.UnroutedQueue}");
    }

    [Fact]
    public async Task Main_queue_dead_letters_to_its_parking_queue_past_the_delivery_limit()
    {
        // M5: a message the broker gives up on (quorum delivery limit) is parked, not dropped. RabbitMQ 4 counts a delivery when a
        // consumer fails with the message unacked (channel or connection closed: a crashing consumer), not on nack-requeue, which the
        // consumer host never uses; so each round takes the message and closes its channel without settling it.
        await using var connection = NewConnection();
        var conn = await connection.GetAsync(Ct);
        await using var ch = await conn.CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [], Ct);
        var id = Guid.NewGuid().ToString();
        await ch.BasicPublishAsync("", queue, mandatory: true, new BasicProperties { MessageId = id, DeliveryMode = DeliveryModes.Persistent },
            Encoding.UTF8.GetBytes("doomed"), Ct);

        var deliveries = 0;
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30) && (await ch.QueueDeclarePassiveAsync($"{queue}.parking", Ct)).MessageCount == 0)
        {
            await using var consumer = await conn.CreateChannelAsync(cancellationToken: Ct);
            if (await consumer.BasicGetAsync(queue, autoAck: false, Ct) is not null) deliveries++;
            else await Task.Delay(50);
            await consumer.CloseAsync(Ct); // unacked: returned to the queue as a failed delivery
        }

        var parked = await PollAsync(() => ch.BasicGetAsync($"{queue}.parking", autoAck: true, Ct));
        Assert.Equal(id, parked.BasicProperties.MessageId);
        Assert.Equal("doomed", Encoding.UTF8.GetString(parked.Body.ToArray()));
        Assert.Equal(Topology.DeliveryLimit + 1, deliveries);
        Assert.Null(await ch.BasicGetAsync(queue, autoAck: true, Ct));
    }

    [Fact]
    public async Task Publish_survives_broker_connection_recovery()
    {
        var clientName = "recover-" + Guid.NewGuid().ToString("N");
        await using var connection = NewConnection(clientName);
        await using var publisher = new EventPublisher(connection);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);
        var queue = "q-" + Guid.NewGuid().ToString("N");
        await Topology.DeclareConsumerQueueAsync(ch, queue, ["crm:crm.lead.*"], [], Ct);
        await publisher.PublishAsync(NewEvent("crm.lead.received"), Ct);

        await CloseServerSideAsync(clientName);

        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await publisher.PublishAsync(NewEvent("crm.lead.received"), Ct);
                break;
            }
            catch (Exception) when (deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                await Task.Delay(250, Ct);
            }
        }

        var check = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await using (check) Assert.Equal(2u, (await check.QueueDeclarePassiveAsync(queue, Ct)).MessageCount);
    }

    [Fact]
    public async Task Unrouted_queue_has_length_cap()
    {
        await using var connection = NewConnection();
        await using (var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct))
            await Topology.DeclareAsync(ch, Ct);

        using var http = new HttpClient { BaseAddress = new Uri(platform.Rabbit.ManagementUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{platform.Rabbit.ManagementUser}:{platform.Rabbit.ManagementPassword}")));

        JsonElement? args = null;
        var deadline = Stopwatch.StartNew();
        while (args is null && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            var resp = await http.GetAsync("/api/queues/%2F/" + Uri.EscapeDataString(Topology.UnroutedQueue), Ct);
            if (resp.IsSuccessStatusCode)
                args = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(Ct)).RootElement.GetProperty("arguments").Clone();
            else
                await Task.Delay(250, Ct); // management stats are refreshed periodically
        }

        Assert.NotNull(args);
        Assert.Equal(100_000, args.Value.GetProperty("x-max-length").GetInt64());
        Assert.Equal("drop-head", args.Value.GetProperty("x-overflow").GetString());
        Assert.Equal("quorum", args.Value.GetProperty("x-queue-type").GetString());
    }

    private async Task CloseServerSideAsync(string clientName)
    {
        using var http = new HttpClient { BaseAddress = new Uri(platform.Rabbit.ManagementUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{platform.Rabbit.ManagementUser}:{platform.Rabbit.ManagementPassword}")));

        var closed = false;
        var deadline = Stopwatch.StartNew();
        while (!closed && deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync("/api/connections", Ct));
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                if (c.TryGetProperty("user_provided_name", out var n) && n.GetString() == clientName)
                {
                    var resp = await http.DeleteAsync("/api/connections/" + Uri.EscapeDataString(c.GetProperty("name").GetString()!), Ct);
                    resp.EnsureSuccessStatusCode();
                    closed = true;
                }
            }
            if (!closed) await Task.Delay(250, Ct); // management stats are refreshed periodically
        }
        Assert.True(closed, "connection never appeared in the management API");
    }

    private static async Task<BasicGetResult> PollAsync(Func<Task<BasicGetResult?>> get)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            var r = await get();
            if (r is not null) return r;
            await Task.Delay(100);
        }
        throw new TimeoutException("no message arrived");
    }
}
