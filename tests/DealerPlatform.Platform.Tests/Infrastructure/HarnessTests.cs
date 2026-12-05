using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;
using StackExchange.Redis;

namespace DealerPlatform.Platform.Tests.Infrastructure;

[Collection("platform")]
public class HarnessTests(PlatformFixture platform)
{
    [Fact]
    public async Task All_three_containers_are_reachable()
    {
        await using (var conn = new SqlConnection(platform.Sql.AppConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand("SELECT 1", conn);
            Assert.Equal(1, (int)(await cmd.ExecuteScalarAsync())!);
        }

        var factory = new ConnectionFactory { Uri = new Uri(platform.Rabbit.AmqpUri) };
        await using (var amqp = await factory.CreateConnectionAsync())
        await using (var channel = await amqp.CreateChannelAsync())
        {
            var queue = "harness-" + Guid.NewGuid().ToString("N");
            var declared = await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: true);
            Assert.Equal(queue, declared.QueueName);
            await channel.QueueDeleteAsync(queue);
        }

        await using var redis = await ConnectionMultiplexer.ConnectAsync(platform.Redis.ConnectionString);
        var pong = await redis.GetDatabase().ExecuteAsync("PING");
        Assert.Equal("PONG", (string?)pong);
    }
}
