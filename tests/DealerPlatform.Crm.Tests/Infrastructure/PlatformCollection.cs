using DealerPlatform.Testing;

namespace DealerPlatform.Crm.Tests.Infrastructure;

// xUnit requires a collection definition to live in the assembly that contains the tests. This assembly gets its own
// containers (SQL Server, RabbitMQ, Redis), shared by every test in it.
[CollectionDefinition("platform")]
public sealed class PlatformCollection : ICollectionFixture<PlatformFixture>;
