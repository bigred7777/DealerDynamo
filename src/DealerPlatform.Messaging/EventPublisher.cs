using System.Text.Json;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace DealerPlatform.Messaging;

public interface IEventPublisher
{
    /// <exception cref="UnroutableMessageException">
    /// The broker returned the message. A key nobody is bound to is not returned: the domain exchange's alternate exchange routes it
    /// to dp.unrouted (ruling R19), so this only happens when that sink is missing (topology not declared).
    /// </exception>
    /// <exception cref="PublishNotConfirmedException">The broker nacked the message or did not confirm in time.</exception>
    Task PublishAsync(IntegrationEvent e, CancellationToken ct);
}

/// <summary>Optional publisher capability: tells whether the broker is reachable and the exchange exists.</summary>
public interface IBrokerProbe
{
    Task<bool> IsHealthyAsync(string exchange, CancellationToken ct);
}

public sealed class UnroutableMessageException(string exchange, string routingKey)
    : Exception($"Message was returned as unroutable (exchange '{exchange}', routing key '{routingKey}').");

public sealed class PublishNotConfirmedException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class EventPublisher(RabbitMqConnection connection, TimeSpan? confirmTimeout = null) : IEventPublisher, IBrokerProbe, IAsyncDisposable
{
    private readonly TimeSpan _timeout = confirmTimeout ?? TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IChannel? _channel;

    public async Task PublishAsync(IntegrationEvent e, CancellationToken ct)
    {
        var domain = ValidateRoutingKey(e.RoutingKey);
        var body = JsonSerializer.SerializeToUtf8Bytes(e, IntegrationEvent.JsonOptions);
        var props = new BasicProperties
        {
            MessageId = e.MessageId.ToString(),
            CorrelationId = e.CorrelationId.ToString(),
            Type = e.Type,
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent,
            Headers = new Dictionary<string, object?> { ["x-tenant-id"] = e.TenantId.ToString() },
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_timeout);
        try
        {
            var channel = await GetChannelAsync(timeout.Token);
            // mandatory stays on: with the alternate exchange in place nothing routable is returned, and a missing sink still surfaces.
            await channel.BasicPublishAsync(domain, e.RoutingKey, mandatory: true, props, body, timeout.Token);
        }
        catch (PublishException ex) when (ex.IsReturn)
        {
            throw new UnroutableMessageException(domain, e.RoutingKey);
        }
        catch (PublishException ex)
        {
            throw new PublishNotConfirmedException($"Broker did not confirm message {e.MessageId}.", ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PublishNotConfirmedException($"No broker confirmation for message {e.MessageId} within {_timeout}.", ex);
        }
    }

    public async Task<bool> IsHealthyAsync(string exchange, CancellationToken ct)
    {
        try
        {
            var conn = await connection.GetAsync(ct);
            await using var ch = await conn.CreateChannelAsync(cancellationToken: ct);
            await ch.ExchangeDeclarePassiveAsync(exchange, ct);
            return true;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Validates "{domain}.{entity}.{event}" with a known domain; a bad key must never reach the shared channel.</summary>
    private static string ValidateRoutingKey(string routingKey)
    {
        var parts = routingKey?.Split('.') ?? [];
        if (parts.Length != 3 || parts.Any(string.IsNullOrWhiteSpace) || !Topology.DomainExchanges.Contains(parts[0]))
            throw new ArgumentException(
                $"Routing key '{routingKey}' must be '{{domain}}.{{entity}}.{{event}}' with domain one of: {string.Join(", ", Topology.DomainExchanges)}.",
                nameof(routingKey));
        return parts[0];
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken ct)
    {
        if (_channel is { IsOpen: true } ch) return ch;
        await _gate.WaitAsync(ct);
        try
        {
            if (_channel is { IsOpen: true } again) return again;
            if (_channel is not null) await _channel.DisposeAsync();
            var conn = await connection.GetAsync(ct);
            _channel = await conn.CreateChannelAsync(
                new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
                ct);
            return _channel;
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync();
        _gate.Dispose();
    }
}
