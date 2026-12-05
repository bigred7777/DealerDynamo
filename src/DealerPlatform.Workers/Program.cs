using DealerPlatform.Workers;

// The background process: the outbox relay and the RabbitMQ consumers (with every registered handler).
await WorkersHost.CreateBuilder(args).Build().RunAsync();
