using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DealerPlatform.Api.Endpoints.Crm;
using DealerPlatform.ServiceDefaults;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;

namespace DealerPlatform.Platform.Tests.Infrastructure;

/// <summary>
/// Plan 5 Task 1: <see cref="ServiceDefaultsExtensions.AddServiceDefaults"/> (OpenTelemetry and service discovery for the Aspire AppHost).
/// It exports nothing unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, leaves the API's health endpoints as they were, and its traces never
/// carry the secret path segments <see cref="DealerPlatform.Api.Hosting.RequestLoggingMiddleware"/> redacts from the request log.
/// </summary>
[Collection("platform")]
public sealed class ServiceDefaultsTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    [Fact]
    public void Service_defaults_do_not_export_without_endpoint()
    {
        // An empty builder: no environment variables (a developer's shell may set OTEL_EXPORTER_OTLP_ENDPOINT).
        var without = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        without.AddServiceDefaults();
        Assert.False(RegistersOtlpExporter(without.Services), "an OTLP exporter was registered without OTEL_EXPORTER_OTLP_ENDPOINT");
        using (var host = without.Build())
            Assert.NotNull(host.Services.GetService<TracerProvider>()); // traces are still collected (in process), just not exported

        // The control: with the variable, the same check finds the exporter (so the assertion above can fail).
        var with = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        with.Configuration.AddInMemoryCollection([new("OTEL_EXPORTER_OTLP_ENDPOINT", "http://127.0.0.1:4317")]);
        with.AddServiceDefaults();
        Assert.True(RegistersOtlpExporter(with.Services), "no OTLP exporter was registered with OTEL_EXPORTER_OTLP_ENDPOINT set");
    }

    [Fact]
    public async Task Service_defaults_keep_health_endpoints()
    {
        // The API host runs the service defaults ...
        Assert.NotNull(_api.Services.GetService<TracerProvider>());
        var client = _api.NewClient();

        // ... and its health routes answer as before (ruling R18: live 200; ready 200 with every dependency up).
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);

        // The Aspire template's own health routes are not added: they answer like any unmapped path (the fallback policy's 401).
        var unmapped = (await client.GetAsync("/no-such-route-" + Guid.NewGuid().ToString("N"))).StatusCode;
        Assert.Equal(HttpStatusCode.Unauthorized, unmapped);
        Assert.Equal(unmapped, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(unmapped, (await client.GetAsync("/alive")).StatusCode);
    }

    [Fact]
    public async Task Traces_do_not_carry_secret_path_segments()
    {
        // Activity listeners are process-wide: other hosts' spans can land here too, so the collection is thread-safe and the
        // assertions cover every span collected.
        var spans = new LockedCollection<Activity>();
        var app = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureOpenTelemetryTracerProvider(t => t.AddInMemoryExporter(spans))));
        await using var _ = app;
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

        var routeKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        const string queryValue = "q0123456789abcdef";
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/webhooks/twilio/{routeKey}/sms?m={queryValue}")
        {
            Content = new StringContent("From=%2B15550000000&Body=hi", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        var response = await client.SendAsync(request);
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);

        // The server span ends after the response is written: wait for it.
        Activity? server = null;
        for (var i = 0; i < 100 && server is null; i++)
        {
            server = spans.Snapshot().FirstOrDefault(a =>
                a.Kind == ActivityKind.Server && Equals(a.GetTagItem("http.route"), ProviderWebhookEndpoints.TwilioInboundPattern));
            if (server is null)
                await Task.Delay(50);
        }

        Assert.NotNull(server);
        foreach (var span in spans.Snapshot())
        {
            foreach (var text in Texts(span))
            {
                Assert.DoesNotContain(routeKey, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(queryValue, text, StringComparison.Ordinal);
                Assert.DoesNotContain("Body=hi", text, StringComparison.Ordinal);
            }
        }

        Assert.Null(server.GetTagItem("url.query"));
    }

    /// <summary>Every text a span carries: names, tags, events (and their tags), links' tags, baggage.</summary>
    private static IEnumerable<string> Texts(Activity span)
    {
        yield return span.DisplayName;
        yield return span.OperationName;
        foreach (var tag in span.TagObjects)
            yield return $"{tag.Key}={tag.Value}";
        foreach (var e in span.Events)
        {
            yield return e.Name;
            foreach (var tag in e.Tags)
                yield return $"{tag.Key}={tag.Value}";
        }

        foreach (var link in span.Links)
            foreach (var tag in link.Tags ?? [])
                yield return $"{tag.Key}={tag.Value}";
        foreach (var item in span.Baggage)
            yield return $"{item.Key}={item.Value}";
    }

    /// <summary>Whether any registration involves a type from the OTLP exporter assembly (its options, factories or builders).</summary>
    private static bool RegistersOtlpExporter(IServiceCollection services)
    {
        var otlp = typeof(OtlpExporterOptions).Assembly;
        return services.Any(d => Involves(d.ServiceType) || Involves(d.ImplementationType) || Involves(d.ImplementationInstance?.GetType()));

        bool Involves(Type? type) =>
            type is not null && (type.Assembly == otlp || (type.IsGenericType && type.GetGenericArguments().Any(Involves)));
    }

    private sealed class LockedCollection<T> : Collection<T>
    {
        private readonly Lock _lock = new();

        public IReadOnlyList<T> Snapshot()
        {
            lock (_lock)
                return [.. Items];
        }

        protected override void InsertItem(int index, T item)
        {
            lock (_lock)
                base.InsertItem(index, item);
        }
    }
}
