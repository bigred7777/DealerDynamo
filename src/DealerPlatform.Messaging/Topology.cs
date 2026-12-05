using RabbitMQ.Client;

namespace DealerPlatform.Messaging;

public static class Topology
{
    public const string RetryExchange = "dp.retry";
    public const string ParkingExchange = "dp.parking";

    public static readonly IReadOnlyList<string> DomainExchanges =
        ["crm", "inventory", "sales", "service", "parts", "accounting", "web", "integration", "platform"];

    /// <summary>
    /// "{queue}.retry.{n}.{delayMs}": the delay is part of the name because x-message-ttl cannot be redeclared
    /// with a different value; changing configured delays declares new queues and leaves old ones idle.
    /// </summary>
    public static string RetryQueueName(string queue, int n, TimeSpan delay) =>
        $"{queue}.retry.{n}.{(long)delay.TotalMilliseconds}";

    /// <summary>Declares the domain, retry and parking exchanges. Idempotent.</summary>
    public static async Task DeclareAsync(IChannel ch, CancellationToken ct)
    {
        foreach (var exchange in DomainExchanges)
            await ch.ExchangeDeclareAsync(exchange, ExchangeType.Topic, durable: true, autoDelete: false, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(RetryExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
        await ch.ExchangeDeclareAsync(ParkingExchange, ExchangeType.Direct, durable: true, autoDelete: false, cancellationToken: ct);
    }

    /// <summary>
    /// Declares a quorum queue bound to each "{exchange}:{routingKeyPattern}" binding, one classic retry queue
    /// per delay (<see cref="RetryQueueName"/>, TTL dead-lettering back to the main queue through the default exchange)
    /// and the parking queue "{queue}.parking". Idempotent. Call <see cref="DeclareAsync"/> first.
    /// </summary>
    public static async Task DeclareConsumerQueueAsync(
        IChannel ch, string queue, IEnumerable<string> bindings, IReadOnlyList<TimeSpan> retryDelays, CancellationToken ct)
    {
        await ch.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);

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

        var parking = $"{queue}.parking";
        await ch.QueueDeclareAsync(parking, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" }, cancellationToken: ct);
        await ch.QueueBindAsync(parking, ParkingExchange, parking, cancellationToken: ct);
    }
}
