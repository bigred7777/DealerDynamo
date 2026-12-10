using DealerPlatform.ServiceDefaults;
using DealerPlatform.Workers;

// The background process: the outbox relay and the RabbitMQ consumers (with every registered handler).
var builder = WorkersHost.CreateBuilder(args);
// Plan 5 Task 1: OpenTelemetry (exported only when OTEL_EXPORTER_OTLP_ENDPOINT is set, as the Aspire AppHost does) and service discovery.
builder.AddServiceDefaults();
await builder.Build().RunAsync();
