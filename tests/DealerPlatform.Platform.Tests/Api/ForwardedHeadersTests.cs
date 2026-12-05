using System.Net;
using DealerPlatform.Api.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>Ruling R17: trusted proxies by address (<c>Hosting:KnownProxies</c>) or CIDR (<c>Hosting:KnownNetworks</c>), and the startup warning.</summary>
public sealed class ForwardedHeadersTests
{
    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static ForwardedHeadersOptions Options(IConfiguration configuration)
    {
        var services = new ServiceCollection();
        services.AddPlatformForwardedHeaders(configuration);
        return services.BuildServiceProvider().GetRequiredService<IOptions<ForwardedHeadersOptions>>().Value;
    }

    [Fact]
    public void Known_networks_are_parsed_from_cidr_and_loaded()
    {
        var options = Options(Config(
            ("Hosting:KnownNetworks:0", "10.0.0.0/8"),
            ("Hosting:KnownNetworks:1", " 2001:db8::/32 "),
            ("Hosting:KnownProxies:0", "192.0.2.10")));

        Assert.Equal([System.Net.IPNetwork.Parse("10.0.0.0/8"), System.Net.IPNetwork.Parse("2001:db8::/32")], options.KnownIPNetworks.ToArray());
        Assert.Equal([IPAddress.Parse("192.0.2.10")], options.KnownProxies.ToArray());
        Assert.True(options.KnownIPNetworks[0].Contains(IPAddress.Parse("10.20.30.40")));
        Assert.False(options.KnownIPNetworks[0].Contains(IPAddress.Parse("11.0.0.1")));
    }

    [Fact]
    public void Nothing_configured_trusts_no_proxy()
    {
        var options = Options(Config());
        Assert.Empty(options.KnownIPNetworks);
        Assert.Empty(options.KnownProxies);
    }

    [Theory]
    [InlineData("Hosting:KnownNetworks:0", "10.0.0.0")]
    [InlineData("Hosting:KnownNetworks:0", "10.0.0.0/33")]
    [InlineData("Hosting:KnownNetworks:0", "not-a-network")]
    [InlineData("Hosting:KnownProxies:0", "10.0.0.0/8")]
    public void Invalid_entries_fail_at_startup_naming_the_setting(string key, string value)
    {
        var e = Assert.Throws<InvalidOperationException>(() => ForwardedHeadersSetup.AddPlatformForwardedHeaders(new ServiceCollection(), Config((key, value))));
        Assert.Contains(key.Split(':')[1], e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Production", null, null, null, true)]
    [InlineData("Staging", null, null, null, true)]
    [InlineData("Production", "10.0.0.0/8", null, null, false)]
    [InlineData("Production", null, "192.0.2.10", null, false)]
    [InlineData("Production", null, null, "true", false)]
    [InlineData("Production", null, null, "false", true)]
    [InlineData("Development", null, null, null, false)]
    public void Startup_warns_outside_development_when_no_proxy_is_configured(string environment, string? network, string? proxy, string? noProxy, bool warns)
    {
        var values = new List<(string, string)>();
        if (network is not null) values.Add(("Hosting:KnownNetworks:0", network));
        if (proxy is not null) values.Add(("Hosting:KnownProxies:0", proxy));
        if (noProxy is not null) values.Add(("Hosting:NoProxy", noProxy));
        using var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs));

        ForwardedHeadersSetup.WarnIfNoProxyConfigured(Config([.. values]), new Env(environment), factory.CreateLogger("test"));

        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        if (warns)
            Assert.Contains("Hosting:KnownProxies", Assert.Single(warnings).Message, StringComparison.Ordinal);
        else
            Assert.Empty(warnings);
    }
}
