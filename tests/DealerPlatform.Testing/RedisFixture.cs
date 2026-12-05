using Testcontainers.Redis;

namespace DealerPlatform.Testing;

/// <summary>One Redis container per test run.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("redis:7-alpine")
        .WithCreateParameterModifier(ContainerResources.Apply)
        .Build();

    /// <summary>Test-only Redis command timeout (R22); production keeps RedisOptions' 500 ms.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(5);

    public string ContainerId => _container.Id;

    /// <summary>StackExchange.Redis connection string (host:port).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
