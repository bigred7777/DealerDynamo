using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Infrastructure;

// xUnit requires a collection definition to live in the assembly that contains the tests.
[CollectionDefinition("platform")]
public sealed class PlatformCollection : ICollectionFixture<PlatformFixture>;
