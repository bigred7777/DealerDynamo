using DealerPlatform.ServiceDefaults;
using DealerPlatform.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

// The background process: the outbox relay and the RabbitMQ consumers (with every registered handler).
var builder = WorkersHost.CreateBuilder(args);
// Plan 5 Task 1: OpenTelemetry (exported only when OTEL_EXPORTER_OTLP_ENDPOINT is set, as the Aspire AppHost does) and service discovery.
builder.AddServiceDefaults();
var host = builder.Build();
var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
try
{
    await host.RunAsync();
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
    // Told to stop while the start was still held for a database that does not answer (SchemaStartupCheck): a normal stop.
}
