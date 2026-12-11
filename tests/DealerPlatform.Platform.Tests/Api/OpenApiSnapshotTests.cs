using System.Net;
using System.Text.Json.Nodes;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Data.Integration;
using DealerPlatform.Testing;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 6 Task 2: the web app's typed client is generated from a committed copy of the OpenAPI document
/// (<c>src/DealerPlatform.Web/openapi/v1.json</c>). This test keeps that copy equal to what the API serves at <c>GET /openapi/v1.json</c>,
/// compared as parsed JSON (formatting does not matter, every name and value does), so an API change cannot leave the client behind.
/// </summary>
[Collection("platform")]
public sealed class OpenApiSnapshotTests(PlatformFixture platform) : IAsyncLifetime
{
    /// <summary>The committed snapshot, relative to the repository root.</summary>
    public const string SnapshotPath = "src/DealerPlatform.Web/openapi/v1.json";

    private const string Regenerate =
        "Regenerate it: dotnet msbuild src/DealerPlatform.Api -t:GenerateOpenApiDocument -p:OpenApiDocumentsDirectory=/tmp/openapi " +
        "and copy the produced JSON (/tmp/openapi/DealerPlatform.Api.json) to " + SnapshotPath + ". The document is written only when the API " +
        "project actually builds: if no file appears, touch a file under src/DealerPlatform.Api and run the command again.";

    private readonly ApiFactory _api = new(platform);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    /// <summary>The repository root: the nearest directory above the test assembly that holds <c>DealerPlatform.sln</c>.</summary>
    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "DealerPlatform.sln")))
                return dir.FullName;
        throw new InvalidOperationException($"No DealerPlatform.sln above {AppContext.BaseDirectory}.");
    }

    [Fact]
    public async Task Committed_snapshot_matches_the_served_document()
    {
        var path = Path.Combine(RepositoryRoot(), SnapshotPath);
        Assert.True(File.Exists(path), $"The OpenAPI snapshot {SnapshotPath} is missing. {Regenerate}");
        var committed = JsonNode.Parse(await File.ReadAllTextAsync(path));

        using var client = _api.NewClient(); // anonymous, as the document is served
        using var response = await client.GetAsync("/openapi/v1.json");
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {raw}");
        var served = JsonNode.Parse(raw);

        Assert.True(JsonNode.DeepEquals(committed, served),
            $"The committed OpenAPI snapshot {SnapshotPath} differs from the served document (first difference at {FirstDifference(committed, served, "$")}). {Regenerate}");
    }

    [Fact]
    public async Task OpenApi_ownership_enum_matches_what_is_sent()
    {
        // Plan 7 Task 1: the dealer view sends "Managed" for a platform connection and the enum name "Dealer" for a dealer-owned one
        // (AdminEndpoints.ProjectConnection); the document, served and committed, says exactly that (it said "Platform" before).
        string?[] sent = [AdminEndpoints.ManagedOwnership, nameof(ConnectionOwnership.Dealer)];
        using var client = _api.NewClient();
        var served = JsonNode.Parse(await client.GetStringAsync("/openapi/v1.json"))!;
        var committed = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(RepositoryRoot(), SnapshotPath)))!;
        foreach (var document in new[] { served, committed })
        {
            var values = document["components"]!["schemas"]!["AdminConnectionView"]!["properties"]!["ownership"]!["enum"]!.AsArray()
                .Select(v => v?.GetValue<string>()).ToArray();
            Assert.Equal(sent, values);
        }
    }

    /// <summary>The JSON path of the first difference between two nodes (for the failure message), or null when they are equal.</summary>
    private static string? FirstDifference(JsonNode? a, JsonNode? b, string at)
    {
        if (JsonNode.DeepEquals(a, b))
            return null;
        switch (a, b)
        {
            case (JsonObject x, JsonObject y):
                foreach (var name in x.Select(p => p.Key).Union(y.Select(p => p.Key)).Order(StringComparer.Ordinal))
                {
                    if (!x.ContainsKey(name) || !y.ContainsKey(name))
                        return $"{at}.{name} ({(x.ContainsKey(name) ? "only in the snapshot" : "only in the served document")})";
                    if (FirstDifference(x[name], y[name], $"{at}.{name}") is { } inner)
                        return inner;
                }
                return at;
            case (JsonArray x, JsonArray y):
                for (var i = 0; i < Math.Min(x.Count, y.Count); i++)
                    if (FirstDifference(x[i], y[i], $"{at}[{i}]") is { } inner)
                        return inner;
                return $"{at} (length {x.Count} vs {y.Count})";
            default:
                return at;
        }
    }
}
