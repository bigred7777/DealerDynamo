namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Marker for <c>WebApplicationFactory&lt;ApiEntryPoint&gt;</c>: the factory finds the entry point through this type's assembly.
/// (<c>Program</c> cannot be used by the tests: the migrator's top-level <c>Program</c> is also visible to them.)
/// </summary>
public sealed class ApiEntryPoint;
