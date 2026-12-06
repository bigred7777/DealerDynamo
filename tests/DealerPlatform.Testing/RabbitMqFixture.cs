using Testcontainers.RabbitMq;

namespace DealerPlatform.Testing;

/// <summary>One RabbitMQ container per test run. Its log is kept in <see cref="BrokerLogPath"/> after the run.</summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    private const ushort ManagementPort = 15672;

    /// <summary>
    /// Exact broker version (verified: <c>rabbitmq-diagnostics server_version</c> = 4.4.1, image sha256:74a59d9520d8). A floating
    /// tag lets the broker change under the suite between runs; bump this deliberately.
    /// </summary>
    public const string Image = "rabbitmq:4.4.1-management-alpine";

    private readonly RabbitMqContainer _container = new RabbitMqBuilder(Image)
        .WithPortBinding(ManagementPort, true)
        .WithCreateParameterModifier(ContainerResources.Apply)
        .Build();

    public string ContainerId => _container.Id;

    public string AmqpUri => _container.GetConnectionString();

    /// <summary>Base URL of the management HTTP API (basic auth: <see cref="ManagementUser"/>/<see cref="ManagementPassword"/>).</summary>
    public string ManagementUrl => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(ManagementPort)}";

    public string ManagementUser => Uri.UnescapeDataString(new Uri(AmqpUri).UserInfo.Split(':')[0]);
    public string ManagementPassword => Uri.UnescapeDataString(new Uri(AmqpUri).UserInfo.Split(':', 2)[1]);

    public async Task InitializeAsync() => await _container.StartAsync();

    /// <summary>Where the broker's log of the run is written when the fixture is disposed (diagnoses 541 INTERNAL_ERROR closes).</summary>
    public static string BrokerLogPath => Path.Combine(AppContext.BaseDirectory, "rabbitmq-broker.log");

    public async Task DisposeAsync()
    {
        try
        {
            var (stdout, stderr) = await _container.GetLogsAsync();
            await File.WriteAllTextAsync(BrokerLogPath, stdout + Environment.NewLine + stderr);
        }
        catch (Exception)
        {
            // Diagnostics only: never fail the run over them.
        }
        await _container.DisposeAsync();
    }
}
