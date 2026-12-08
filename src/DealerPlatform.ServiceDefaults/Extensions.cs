using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace DealerPlatform.ServiceDefaults;

/// <summary>
/// What every DealerPlatform host adds for local orchestration (Plan 5 Task 1, the Aspire AppHost): OpenTelemetry traces, metrics and
/// logs, and service discovery for HttpClients.
/// <list type="bullet">
/// <item>Nothing leaves the process unless <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (the AppHost sets it to its dashboard): only then are
/// the OTLP exporter and the OpenTelemetry log provider added. The JSON console logs are untouched either way.</item>
/// <item>No health endpoint is added or changed: the API maps its own <c>/health/live</c> and <c>/health/ready</c>, which are not traced.</item>
/// <item>Spans carry no request body (never recorded), no query string, and no raw server path: a server span's <c>url.path</c> becomes its
/// route pattern (<c>/webhooks/twilio/{routeKey}/sms</c>), or is dropped when no route matched, so the bearer secrets some public routes put
/// in the path (webhook route keys, intake and unsubscribe tokens) never reach a trace. Client spans keep only the scheme, host and port of
/// their URL: provider calls put customer contact data in the path (SendGrid suppressions by email address). Span names never carry a raw path.</item>
/// <item>Service discovery resolves <c>http://name</c> style addresses from configuration; any other address passes through unchanged. No
/// resilience handler is added: retrying provider calls (sends) is the callers' decision.</item>
/// </list>
/// </summary>
public static class ServiceDefaultsExtensions
{
    /// <summary>The standard variable that turns the OTLP export on.</summary>
    public const string OtlpEndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>The API's health routes; probes are not traced.</summary>
    private static readonly PathString[] HealthPaths = [new("/health/live"), new("/health/ready")];

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.ConfigureOpenTelemetry();
        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http => http.AddServiceDiscovery());
        return builder;
    }

    /// <summary>Whether <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set (environment variables reach the configuration).</summary>
    private static bool ExportsTelemetry(IHostApplicationBuilder builder) =>
        !string.IsNullOrWhiteSpace(builder.Configuration[OtlpEndpointVariable]);

    private static void ConfigureOpenTelemetry(this IHostApplicationBuilder builder)
    {
        var telemetry = builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation())
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddAspNetCoreInstrumentation(o => o.Filter = context => !HealthPaths.Contains(context.Request.Path))
                .AddHttpClientInstrumentation()
                // Added before any exporter (UseOtlpExporter below, or a test's), so every exporter sees the redacted span.
                .AddProcessor(new SecretFreeSpanProcessor()));

        if (!ExportsTelemetry(builder))
            return;

        // The log provider only when exporting: the JSON console stays the hosts' only log output otherwise. The hosts' logging filters
        // (RequestLoggingMiddleware.DisableRawRequestPathLogging in the API) apply to this provider too.
        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });
        telemetry.UseOtlpExporter();
    }

    /// <summary>
    /// Removes what a span must not carry, when it ends and before any exporter sees it: the query string (<c>url.query</c>); on a server span
    /// the raw <c>url.path</c>, replaced by its route pattern (<c>http.route</c>) or dropped when no route matched; on a client span every part
    /// of the URL but its origin (<c>url.full</c> becomes <c>scheme://host:port</c>; <c>url.path</c> and <c>url.template</c> are dropped).
    /// An HTTP span's name becomes its method, plus the route pattern on a matched server span.
    /// </summary>
    internal sealed class SecretFreeSpanProcessor : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            data.SetTag("url.query", null);
            // Only HTTP spans (they carry the method) are renamed; other spans keep their names.
            var method = data.GetTagItem("http.request.method") as string;
            switch (data.Kind)
            {
                case ActivityKind.Server:
                    var route = data.GetTagItem("http.route") as string;
                    if (data.GetTagItem("url.path") is not null)
                        data.SetTag("url.path", route);
                    if (method is not null)
                        data.DisplayName = route is null ? method : $"{method} {route}";
                    break;
                case ActivityKind.Client:
                    if (data.GetTagItem("url.full") is string full)
                        data.SetTag("url.full", Uri.TryCreate(full, UriKind.Absolute, out var url) ? url.GetLeftPart(UriPartial.Authority) : null);
                    data.SetTag("url.path", null);
                    data.SetTag("url.template", null);
                    if (method is not null)
                        data.DisplayName = method;
                    break;
            }
        }
    }
}
