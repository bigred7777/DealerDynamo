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

        foreach (var exchange in Topology.DomainExchanges.Append(Topology.RetryExchange).Append(Topology.ParkingExchange))
            await ch.ExchangeDeclarePassiveAsync(exchange, Ct);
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
    public async Task Unroutable_routing_key_throws_UnroutableMessageException()
    {
        await using var connection = NewConnection();
        await using var publisher = new EventPublisher(connection);
        await using var ch = await (await connection.GetAsync(Ct)).CreateChannelAsync(cancellationToken: Ct);
        await Topology.DeclareAsync(ch, Ct);

        await Assert.ThrowsAsync<UnroutableMessageException>(
            () => publisher.PublishAsync(NewEvent("crm.nobody.listens"), Ct));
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
