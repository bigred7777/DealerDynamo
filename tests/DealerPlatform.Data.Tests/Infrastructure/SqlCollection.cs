using DealerPlatform.Testing;

namespace DealerPlatform.Data.Tests.Infrastructure;

// xUnit requires a collection definition to live in the assembly that contains the tests.
[CollectionDefinition("sql")]
public sealed class SqlCollection : ICollectionFixture<SqlServerFixture>;
