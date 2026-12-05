using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;

namespace DealerPlatform.Testing;

/// <summary>
/// CPUs for the test containers (R22): each container asks for <see cref="CpusVariable"/> CPUs (default <see cref="DefaultCpus"/>),
/// capped at the Docker host's CPU count because Docker refuses a <c>--cpus</c> above it. If the host's count cannot be read, no
/// limit is applied.
/// </summary>
public static class ContainerResources
{
    public const string CpusVariable = "DEALERPLATFORM_TEST_CONTAINER_CPUS";
    public const int DefaultCpus = 4;

    private static readonly Lazy<long?> HostCpus = new(QueryHostCpus);

    /// <summary>The CPUs each container gets on this host, or null for no limit.</summary>
    public static int? Cpus => EffectiveCpus(Environment.GetEnvironmentVariable(CpusVariable), HostCpus.Value);

    /// <summary>The requested count (unparseable or non-positive means <see cref="DefaultCpus"/>) capped at <paramref name="hostCpus"/>; null when the host count is unknown.</summary>
    public static int? EffectiveCpus(string? requested, long? hostCpus)
    {
        if (hostCpus is not > 0)
            return null;
        var wanted = int.TryParse(requested, out var n) && n > 0 ? n : DefaultCpus;
        return (int)Math.Min(wanted, hostCpus.Value);
    }

    /// <summary>For <c>WithCreateParameterModifier</c>: sets <c>HostConfig.NanoCPUs</c>.</summary>
    public static void Apply(CreateContainerParameters parameters)
    {
        if (Cpus is not { } cpus)
            return;
        parameters.HostConfig ??= new HostConfig();
        parameters.HostConfig.NanoCPUs = cpus * 1_000_000_000L;
    }

    /// <summary>The NanoCPUs a running container was created with (0 = unlimited).</summary>
    public static async Task<long> NanoCpusAsync(string containerId)
    {
        using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
        return (await client.Containers.InspectContainerAsync(containerId)).HostConfig?.NanoCPUs ?? 0;
    }

    private static long? QueryHostCpus()
    {
        try
        {
            using var client = TestcontainersSettings.OS.DockerEndpointAuthConfig.GetDockerClientBuilder(Guid.Empty).Build();
            return client.System.GetSystemInfoAsync().GetAwaiter().GetResult().NCPU;
        }
        catch (Exception)
        {
            return null; // no limit rather than a failed run
        }
    }
}
