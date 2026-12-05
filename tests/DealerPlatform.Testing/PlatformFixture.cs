namespace DealerPlatform.Testing;

/// <summary>SQL Server, RabbitMQ and Redis started in parallel, shared by every test in the "platform" collection.</summary>
public sealed class PlatformFixture : IAsyncLifetime
{
    public SqlServerFixture Sql { get; } = new();

    public RabbitMqFixture Rabbit { get; } = new();

    public RedisFixture Redis { get; } = new();

    public async Task InitializeAsync() =>
        await Task.WhenAll(Sql.InitializeAsync(), Rabbit.InitializeAsync(), Redis.InitializeAsync());

    public async Task DisposeAsync() =>
        await Task.WhenAll(Sql.DisposeAsync(), Rabbit.DisposeAsync(), Redis.DisposeAsync());
}
