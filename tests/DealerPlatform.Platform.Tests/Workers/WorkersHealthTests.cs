using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Workers;

/// <summary>Ruling R18: the broker check lives with the process that uses the broker (Workers), not the API.</summary>
[Collection("platform")]
public sealed class WorkersHealthTests(PlatformFixture platform)
{
    private IHost Build(string amqpUri) => WorkersHost.CreateBuilder([], new Dictionary<string, string?>
    {
        ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
        ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
        ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
        ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
        ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
        ["ConnectionStrings:KillSwitch"] = platform.Sql.KillSwitchConnectionString,
        // Plan 4 Task 15: outside Development the Workers choose their KEK at startup, as the API does (the run's test KEK, explicitly allowed).
        ["Security:Kek:Provider"] = "Local",
        ["Security:AllowLocalKek"] = "true",
        ["Encryption:LocalKek"] = DealerPlatform.Testing.Api.IdentityTestHost.Kek,
        ["RabbitMq:Uri"] = amqpUri,
        ["RabbitMq:ClientName"] = "health-" + Guid.NewGuid().ToString("N")[..8],
        ["Redis:ConnectionString"] = platform.Redis.ConnectionString,
        ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..12],
        ["Redis:SyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
        ["Redis:AsyncTimeout"] = RedisFixture.CommandTimeout.ToString("c"),
    }).Build();

    [Fact]
    public async Task Workers_broker_check_is_healthy_when_rabbitmq_answers()
    {
        using var host = Build(platform.Rabbit.AmqpUri);

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Healthy, report.Entries["rabbitmq"].Status);
    }

    [Fact]
    public async Task Workers_broker_check_is_unhealthy_when_rabbitmq_is_unreachable()
    {
        using var host = Build("amqp://guest:guest@127.0.0.1:1/");

        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        Assert.Equal(HealthStatus.Unhealthy, report.Entries["rabbitmq"].Status);
        Assert.Null(report.Entries["rabbitmq"].Exception); // the report carries no connection detail
    }
}
