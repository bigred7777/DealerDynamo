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
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Trace;

namespace DealerPlatform.Platform.Tests.Infrastructure;

/// <summary>
/// Plan 5 Task 1: <see cref="ServiceDefaultsExtensions.AddServiceDefaults"/> (OpenTelemetry and service discovery for the Aspire AppHost).
/// It exports nothing unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, leaves the API's health endpoints as they were, and its traces never
/// carry the secret path segments <see cref="DealerPlatform.Api.Hosting.RequestLoggingMiddleware"/> redacts from the request log, nor the
/// path of an outgoing call (the SendGrid clients put customer email addresses in theirs).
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
        var spans = new SpanCopies();
        var app = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureOpenTelemetryTracerProvider(spans.AttachTo)));
        await using var _ = app;
        var client = NewClient(app);
        // Activity listeners are process-wide: this test's requests are told apart from other hosts' by their user agent.
        var agent = NewUserAgent();

        var routeKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        const string queryValue = "q0123456789abcdef";
        var response = await PostAsync(client, agent, $"/webhooks/twilio/{routeKey}/sms?m={queryValue}");
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);

        var server = await spans.WaitForAsync(a => a.Kind == ActivityKind.Server && a.Tag("user_agent.original") == agent);
        Assert.Equal(ProviderWebhookEndpoints.TwilioInboundPattern, server.Tag("http.route"));
        Assert.Equal(ProviderWebhookEndpoints.TwilioInboundPattern, server.Tag("url.path"));
        Assert.Equal("POST " + ProviderWebhookEndpoints.TwilioInboundPattern, server.DisplayName);
        Assert.Null(server.Tag("url.query"));
        spans.AssertNoneContains(routeKey, queryValue, "Body=hi");
    }

    [Fact]
    public async Task Traces_of_unmatched_paths_do_not_carry_their_segments()
    {
        var spans = new SpanCopies();
        var app = _api.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.ConfigureOpenTelemetryTracerProvider(spans.AttachTo)));
        await using var _ = app;
        var client = NewClient(app);
        var agent = NewUserAgent();

        // No route matches (the action segment is missing): nothing names the secret-looking segment, not url.path, not the span name.
        var routeKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        var response = await PostAsync(client, agent, $"/webhooks/twilio/{routeKey}");
        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);

        var server = await spans.WaitForAsync(a => a.Kind == ActivityKind.Server && a.Tag("user_agent.original") == agent);
        Assert.Null(server.Tag("http.route"));
        Assert.Null(server.Tag("url.path"));
        Assert.Equal("POST", server.DisplayName);
        spans.AssertNoneContains(routeKey);
    }

    [Fact]
    public async Task Outgoing_call_spans_carry_only_the_origin()
    {
        // The SendGrid clients put customer email addresses in the path (/v3/asm/suppressions/global/{email}).
        var spans = new SpanCopies();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = Environments.Development });
        builder.AddServiceDefaults();
        builder.Services.ConfigureOpenTelemetryTracerProvider(spans.AttachTo);
        // A stub server on loopback, reached through the real SocketsHttpHandler (whose diagnostics create the client span; a stub primary
        // handler would bypass them). Every connection goes to the stub, whatever host the URL names, so no DNS is involved.
        await using var stub = new StubServer();
        builder.Services.AddHttpClient("provider").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { ConnectCallback = stub.ConnectAsync });
        using var host = builder.Build();
        await host.StartAsync();
        try
        {
            var origin = $"http://h{Guid.NewGuid():N}.provider.example";
            var email = $"jane.{Guid.NewGuid():N}@example.com";
            var client = host.Services.GetRequiredService<IHttpClientFactory>().CreateClient("provider");
            using (var response = await client.DeleteAsync($"{origin}/v3/asm/suppressions/global/{Uri.EscapeDataString(email)}?on-behalf-of=sub1"))
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

            var hostName = new Uri(origin).Host;
            var span = await spans.WaitForAsync(a => a.Kind == ActivityKind.Client && a.Tag("server.address") == hostName);
            Assert.Equal(origin, span.Tag("url.full"));
            Assert.Null(span.Tag("url.path"));
            Assert.Null(span.Tag("url.template"));
            Assert.Null(span.Tag("url.query"));
            Assert.Equal("DELETE", span.DisplayName);
            spans.AssertNoneContains(email, Uri.EscapeDataString(email), "suppressions", "on-behalf-of");
        }
        finally
        {
            await host.StopAsync();
        }
    }

    private static HttpClient NewClient(WebApplicationFactory<DealerPlatform.Api.Hosting.ApiEntryPoint> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });

    private static string NewUserAgent() => "service-defaults-test-" + Guid.NewGuid().ToString("N");

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string userAgent, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent("From=%2B15550000000&Body=hi", Encoding.UTF8, "application/x-www-form-urlencoded"),
        };
        request.Headers.UserAgent.ParseAdd(userAgent);
        return await client.SendAsync(request);
    }

    /// <summary>Whether any registration involves a type from the OTLP exporter assembly (its options, factories or builders).</summary>
    private static bool RegistersOtlpExporter(IServiceCollection services)
    {
        var otlp = typeof(OtlpExporterOptions).Assembly;
        return services.Any(d => Involves(d.ServiceType) || Involves(d.ImplementationType) || Involves(d.ImplementationInstance?.GetType()));

        bool Involves(Type? type) =>
            type is not null && (type.Assembly == otlp || (type.IsGenericType && type.GetGenericArguments().Any(Involves)));
    }

    /// <summary>What a span carried when it was exported (copied, so a later change to the Activity cannot hide a leak).</summary>
    private sealed record SpanCopy(ActivityKind Kind, string DisplayName, IReadOnlyList<KeyValuePair<string, string?>> Tags, IReadOnlyList<string> Texts)
    {
        public string? Tag(string key) => Tags.FirstOrDefault(t => t.Key == key).Value;
    }

    /// <summary>
    /// A test exporter that copies each span's names, tags, events, links' tags and baggage at export time. Thread-safe: activity listeners
    /// are process-wide, so other hosts' spans land here too.
    /// </summary>
    private sealed class SpanCopies : BaseExporter<Activity>
    {
        private readonly Lock _lock = new();
        private readonly List<SpanCopy> _spans = [];

        /// <summary>Registered after the service defaults' processor, where a real exporter sits.</summary>
        public void AttachTo(TracerProviderBuilder tracing) => tracing.AddProcessor(new SimpleActivityExportProcessor(this));

        public override ExportResult Export(in Batch<Activity> batch)
        {
            var copies = new List<SpanCopy>();
            foreach (var span in batch)
            {
                var tags = span.TagObjects.Select(t => new KeyValuePair<string, string?>(t.Key, t.Value?.ToString())).ToList();
                var texts = new List<string> { span.DisplayName, span.OperationName };
                texts.AddRange(tags.Select(t => $"{t.Key}={t.Value}"));
                foreach (var e in span.Events)
                {
                    texts.Add(e.Name);
                    texts.AddRange(e.Tags.Select(t => $"{t.Key}={t.Value}"));
                }

                foreach (var link in span.Links)
                    texts.AddRange((link.Tags ?? []).Select(t => $"{t.Key}={t.Value}"));
                texts.AddRange(span.Baggage.Select(b => $"{b.Key}={b.Value}"));
                copies.Add(new SpanCopy(span.Kind, span.DisplayName, tags, texts));
            }

            lock (_lock)
                _spans.AddRange(copies);
            return ExportResult.Success;
        }

        private List<SpanCopy> Snapshot()
        {
            lock (_lock)
                return [.. _spans];
        }

        /// <summary>The first exported span matching <paramref name="predicate"/>; a span ends after its response is written, so this waits.</summary>
        public async Task<SpanCopy> WaitForAsync(Func<SpanCopy, bool> predicate)
        {
            for (var i = 0; i < 100; i++)
            {
                if (Snapshot().FirstOrDefault(predicate) is { } span)
                    return span;
                await Task.Delay(50);
            }

            throw new Xunit.Sdk.XunitException("The expected span was not exported.");
        }

        /// <summary>No exported span carries any of <paramref name="values"/> in any text.</summary>
        public void AssertNoneContains(params string[] values)
        {
            foreach (var span in Snapshot())
                foreach (var text in span.Texts)
                    foreach (var value in values)
                        Assert.DoesNotContain(value, text, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Answers every request on every connection with 204 No Content (HTTP/1.1, keep-alive).</summary>
    private sealed class StubServer : IAsyncDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _accepting;

        public StubServer()
        {
            _listener.Start();
            _accepting = AcceptAsync();
        }

        public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            var client = new System.Net.Sockets.TcpClient();
            await client.ConnectAsync((IPEndPoint)_listener.LocalEndpoint, ct);
            return client.GetStream();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                    _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task ServeAsync(System.Net.Sockets.TcpClient connection)
        {
            using var _ = connection;
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            try
            {
                while (true)
                {
                    // Read the request head (DELETE without a body), then answer.
                    string? line;
                    do
                        line = await reader.ReadLineAsync(_stop.Token);
                    while (line is { Length: > 0 });
                    if (line is null)
                        return;
                    await stream.WriteAsync("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _stop.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _accepting;
            _stop.Dispose();
        }
    }
}
