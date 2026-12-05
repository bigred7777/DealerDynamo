using Testcontainers.Redis;

namespace DealerPlatform.Testing;

/// <summary>One Redis container per test run.</summary>
public sealed class RedisFixture : IAsyncLifetime
{
    private readonly RedisContainer _container = new RedisBuilder("redis:7-alpine").Build();

    /// <summary>StackExchange.Redis connection string (host:port).</summary>
    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();
}
