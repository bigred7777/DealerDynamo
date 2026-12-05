using RabbitMQ.Client;

namespace DealerPlatform.Messaging;

public static class Topology
{
    public const string RetryExchange = "dp.retry";
    public const string ParkingExchange = "dp.parking";

    /// <summary>Fanout exchange every domain exchange names as its <c>alternate-exchange</c> (ruling R19).</summary>
    public const string UnroutedExchange = "dp.unrouted";

    /// <summary>Quorum queue bound to <see cref="UnroutedExchange"/>: events nobody was subscribed to when they were published.</summary>
    public const string UnroutedQueue = "dp.unrouted";

    /// <summary>
    /// Length cap of <see cref="UnroutedQueue"/>. Nobody drains it routinely, so unbounded it would grow until the broker's disk alarm
    /// blocks every publisher. <c>drop-head</c> (not <c>reject-publish</c>) because a full sink must never refuse the alternate-exchange
    /// route: the oldest unrouted event is discarded instead and the publisher's confirm still succeeds.
    /// Queue arguments cannot change on redeclaration: a broker holding dp.unrouted from before the cap answers PRECONDITION_FAILED
    /// until the queue is deleted (no broker had been deployed when this changed).
    /// </summary>
    public const int UnroutedMaxLength = 100_000;

    public static readonly IReadOnlyList<string> DomainExchanges =
        ["crm", "inventory", "sales", "service", "parts", "accounting", "web", "integration", "platform"];

    /// <summary>
    /// "{queue}.retry.{n}.{delayMs}": the delay is part of the name because x-message-ttl cannot be redeclared
    /// with a different value; changing configured delays declares new queues and leaves old ones idle.
    /// </summary>
    public static string RetryQueueName(string queue, int n, TimeSpan delay) =>
        $"{queue}.retry.{n}.{(long)delay.TotalMilliseconds}";

    /// <summary>
    /// A quorum queue gives up on a message after this many returns (requeues); <see cref="DeclareConsumerQueueAsync"/> then
    /// dead-letters it to the queue's parking queue. RabbitMQ 4's default, stated so the behaviour does not depend on the broker.
    /// </summary>
    public const int DeliveryLimit = 20;

    /// <summary>
    /// Declares the unrouted sink (<see cref="UnroutedExchange"/> fanout → quorum queue <see cref="UnroutedQueue"/>), then the
    /// domain exchanges, each with <c>alternate-exchange = dp.unrouted</c> (ruling R19): an event no queue is bound for yet is
    /// accepted by the broker, routed to dp.unrouted and confirmed, so the publisher's mandatory flag never sees a return for it
    /// and the outbox counts it as dispatched (operators inspect or purge dp.unrouted). Then the retry and parking exchanges.
    /// Idempotent. Exchange arguments cannot change on redeclaration: a broker holding the domain exchanges from before R19
    /// (no alternate exchange) answers PRECONDITION_FAILED until they are deleted (no broker had been deployed when this changed).
    /// </summary>
    public static async Task DeclareAsync(IChannel ch, CancellationToken ct)
    {
        await ch.ExchangeDeclareAsync(UnroutedExchange, ExchangeType.Fanout, durable: true, autoDelete: false, cancellationToken: ct);
        await ch.QueueDeclareAsync(UnroutedQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-max-length"] = UnroutedMaxLength,
                ["x-overflow"] = "drop-head",
            }, cancellationToken: ct);
        await ch.QueueBindAsync(UnroutedQueue, UnroutedExchange, "", cancellationToken: ct);

        var domainArguments = new Dictionary<string, object?> { ["alternate-exchange"] = UnroutedExchange };
        foreach (var exchange in DomainExchanges)
            await ch.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, arguments: domainArguments, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(RetryExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(ParkingExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
    }

    /// <summary>
    /// Declares a quorum queue bound to each "{exchange}:{routingKeyPattern}" binding, one classic retry queue
    /// per delay (<see cref="RetryQueueName"/>, TTL dead-lettering back to the main queue through the default exchange)
    /// and the parking queue "{queue}.parking". Idempotent. Call <see cref="DeclareAsync"/> first.
    /// <para>
    /// The main queue dead-letters to its parking queue (through <see cref="ParkingExchange"/>) when the broker gives up on a message
    /// (more than <see cref="DeliveryLimit"/> returns), instead of dropping it (M5). Strategy <c>at-least-once</c>: the quorum
    /// queue keeps the message until the parking queue confirms it, so a broker failure mid-dead-letter cannot lose it. RabbitMQ only
    /// honours at-least-once with <c>x-overflow = reject-publish</c> (otherwise it silently falls back to at-most-once); no length
    /// limit is set, so that overflow mode never refuses a publish in practice.
    /// </para>
    /// </summary>
    public static async Task DeclareConsumerQueueAsync(
        IChannel ch, string queue, IEnumerable<string> bindings, IReadOnlyList<TimeSpan> retryDelays, CancellationToken ct)
    {
        var parking = $"{queue}.parking";
        await ch.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-delivery-limit"] = DeliveryLimit,
                ["x-dead-letter-exchange"] = ParkingExchange,
                ["x-dead-letter-routing-key"] = parking,
                ["x-dead-letter-strategy"] = "at-least-once",
                ["x-overflow"] = "reject-publish",
            }, cancellationToken: ct);

        foreach (var binding in bindings)
        {
            var split = binding.IndexOf(':');
            if (split <= 0 || split == binding.Length - 1)
                throw new ArgumentException($"Binding '{binding}' must be '{{exchange}}:{{routingKeyPattern}}'.", nameof(bindings));
            await ch.QueueBindAsync(queue, binding[..split], binding[(split + 1)..], cancellationToken: ct);
        }

        for (var i = 0; i < retryDelays.Count; i++)
        {
            var retryQueue = RetryQueueName(queue, i + 1, retryDelays[i]);
            await ch.QueueDeclareAsync(retryQueue, durable: true, exclusive: false, autoDelete: false,
                arguments: new Dictionary<string, object?>
                {
                    ["x-queue-type"] = "classic",
                    ["x-message-ttl"] = (long)retryDelays[i].TotalMilliseconds,
                    ["x-dead-letter-exchange"] = "",
                    ["x-dead-letter-routing-key"] = queue,
                }, cancellationToken: ct);
            await ch.QueueBindAsync(retryQueue, RetryExchange, retryQueue, cancellationToken: ct);
        }

        await ch.QueueDeclareAsync(parking, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
        await ch.QueueBindAsync(parking, ParkingExchange, parking, cancellationToken: ct);
    }
}
