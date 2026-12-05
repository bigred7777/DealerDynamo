using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Infrastructure;

/// <summary>R22: each test container asks for DEALERPLATFORM_TEST_CONTAINER_CPUS (default 4) CPUs, capped at the Docker host's count.</summary>
[Collection("platform")]
public sealed class ContainerResourcesTests(PlatformFixture platform)
{
    [Theory]
    [InlineData(null, 2L, 2)]  // default 4, capped at a 2-CPU host
    [InlineData(null, 8L, 4)]  // default 4
    [InlineData("4", 8L, 4)]
    [InlineData("1", 8L, 1)]
    [InlineData("16", 8L, 8)]
    [InlineData("abc", 8L, 4)] // unusable value: the default
    [InlineData("0", 8L, 4)]
    [InlineData("4", null, null)] // host CPU count unknown: no limit
    [InlineData("4", 0L, null)]
    public void Effective_cpus_are_the_request_capped_at_the_host(string? requested, long? hostCpus, int? expected) =>
        Assert.Equal(expected, ContainerResources.EffectiveCpus(requested, hostCpus));

    [Fact]
    public async Task Containers_are_created_with_the_effective_cpu_limit()
    {
        var expected = ContainerResources.Cpus is { } cpus ? cpus * 1_000_000_000L : 0L;
        Assert.Equal(expected, await ContainerResources.NanoCpusAsync(platform.Redis.ContainerId));
        Assert.Equal(expected, await ContainerResources.NanoCpusAsync(platform.Sql.ContainerId));
        Assert.Equal(expected, await ContainerResources.NanoCpusAsync(platform.Rabbit.ContainerId));
    }

    [Fact]
    public void Test_redis_timeouts_are_five_seconds_and_production_keeps_500_ms()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RedisFixture.CommandTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(500), new DealerPlatform.Caching.RedisOptions().SyncTimeout);
        Assert.Equal(TimeSpan.FromMilliseconds(500), new DealerPlatform.Caching.RedisOptions().AsyncTimeout);
        using var api = new Api.ApiFactory(platform);
        var options = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetRequiredService<DealerPlatform.Caching.RedisOptions>(api.Services);
        Assert.Equal(RedisFixture.CommandTimeout, options.SyncTimeout);
        Assert.Equal(RedisFixture.CommandTimeout, options.AsyncTimeout);
    }
}
