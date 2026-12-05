using Testcontainers.RabbitMq;

namespace DealerPlatform.Testing;

/// <summary>One RabbitMQ container per test run.</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const ushort ManagementPort = 15672;
    private readonly RabbitMqContainer _container = new RabbitMqBuilder("rabbitmq:4-management-alpine")
        .WithPortBinding(ManagementPort, true)
        .Build();

    public string AmqpUri => _container.GetConnectionString();

    /// <summary>Base URL of the management HTTP API (basic auth: <see cref="ManagementUser"/>/<see cref="ManagementPassword"/>).</summary>
    public string ManagementUrl => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}";

    public string ManagementUser => Uri.UnescapeDataString(new Uri(AmqpUri).UserInfo.Split(':')[0]);
    public string ManagementPassword => Uri.UnescapeDataString(new Uri(AmqpUri).UserInfo.Split(':', 2)[1]);

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
