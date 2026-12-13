using System.Text.Json;
using DealerPlatform.Api.Endpoints.Admin;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management final review C2: the shared vectors of names and addresses (<see cref="VectorsPath"/>), each with the server's verdict,
/// checked here against the server's own rules (<c>AdminEndpoints.ValidName</c> and <c>ValidEmail</c>). The web app's personRules.test.ts
/// reads the same file and checks that the page accepts every value the server accepts.
/// </summary>
public sealed class AdminPeopleRuleVectorTests
{
    /// <summary>The vectors, relative to the repository root.</summary>
    public const string VectorsPath = "src/DealerPlatform.Web/src/features/admin/people/personRules.vectors.json";

    private static string RepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "DealerPlatform.sln")))
                return dir.FullName;
        throw new InvalidOperationException($"No DealerPlatform.sln above {AppContext.BaseDirectory}.");
    }

    private static List<(string Value, string Server, string Note)> Vectors(string kind)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), VectorsPath)));
        return [.. doc.RootElement.GetProperty(kind).EnumerateArray()
            .Select(v => (v.GetProperty("value").GetString()!, v.GetProperty("server").GetString()!, v.GetProperty("note").GetString()!))];
    }

    [Fact]
    public void Every_name_vector_gets_the_servers_verdict()
    {
        var names = Vectors("names");
        Assert.Contains(names, v => v.Server == "accept");
        Assert.Contains(names, v => v.Server == "refuse");
        Assert.All(names, v =>
        {
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            AdminEndpoints.ValidName(v.Value, errors);
            Assert.True(v.Server == (errors.ContainsKey("displayName") ? "refuse" : "accept"), $"name vector \"{v.Note}\": the server does not {v.Server} it");
        });
    }

    [Fact]
    public void Every_address_vector_gets_the_servers_verdict()
    {
        var addresses = Vectors("addresses");
        Assert.Contains(addresses, v => v.Server == "accept");
        Assert.Contains(addresses, v => v.Server == "refuse");
        Assert.All(addresses, v =>
        {
            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            AdminEndpoints.ValidEmail(v.Value, errors);
            Assert.True(v.Server == (errors.ContainsKey("email") ? "refuse" : "accept"), $"address vector \"{v.Note}\": the server does not {v.Server} it");
        });
    }
}
