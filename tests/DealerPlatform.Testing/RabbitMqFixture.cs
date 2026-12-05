using Testcontainers.RabbitMq;

namespace DealerPlatform.Testing;

/// <summary>One RabbitMQ container per test run.</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();

    public string AmqpUri => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
