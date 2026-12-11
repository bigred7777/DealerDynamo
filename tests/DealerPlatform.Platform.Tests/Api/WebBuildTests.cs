using System.Net;
using System.Text.RegularExpressions;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 6 Task 16: the real production build of the staff console (<c>npm run build</c> in <c>src/DealerPlatform.Web</c>, written to
/// <c>src/DealerPlatform.Api/wwwroot</c>), served by the test host as the API serves it. The built <c>index.html</c> has no inline script or
/// style (the Content-Security-Policy refuses both), every file it and its style sheets refer to exists and is served, and the page carries
/// the policy. Runs only when a build exists (or <see cref="WebBuildFactAttribute.Variable"/> names one), or always with
/// <see cref="WebBuildFactAttribute.RequireVariable"/><c>=1</c>, when a missing build fails; the build is read, never changed.
/// The browser half of this check (no CSP violation while the app runs) is the Playwright project <c>production</c> (<c>npm run e2e:build</c>).
/// </summary>
[Collection("platform")]
public sealed partial class WebBuildTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Csp =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    private static readonly Uri Base = new("https://localhost");

    private readonly ApiFactory _api = new(platform);

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private static string Build()
    {
        var directory = WebBuildFactAttribute.BuildDirectory();
        Assert.True(directory is not null && File.Exists(Path.Combine(directory, "index.html")),
            $"No staff console build in {directory ?? "(no DealerPlatform.sln found)"}: run `npm run build` in src/DealerPlatform.Web ({WebBuildFactAttribute.RequireVariable} is set, so a missing build fails).");
        return directory!;
    }

    private HttpClient Client() =>
        _api.WithWebHostBuilder(b => b.UseWebRoot(Build()))
            .CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = Base, AllowAutoRedirect = false, HandleCookies = false });

    private static string Index() => File.ReadAllText(Path.Combine(Build(), "index.html"));

    [GeneratedRegex(@"<script\b(?<attributes>[^>]*)>(?<body>.*?)</script\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptElement();

    [GeneratedRegex(@"<style\b", RegexOptions.IgnoreCase)]
    private static partial Regex StyleElement();

    [GeneratedRegex(@"<[^>]*\s(style|on[a-z]+)\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineAttribute();

    [GeneratedRegex(@"\s(?:src|href)\s*=\s*""(?<url>[^""]+)""", RegexOptions.IgnoreCase)]
    private static partial Regex Reference();

    [GeneratedRegex(@"url\(\s*['""]?(?<url>[^'"")]+)['""]?\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

    [WebBuildFact]
    public void Index_has_no_inline_script_or_style()
    {
        var index = Index();

        var scripts = ScriptElement().Matches(index);
        Assert.NotEmpty(scripts);
        foreach (Match script in scripts)
        {
            Assert.Contains("src=", script.Groups["attributes"].Value, StringComparison.OrdinalIgnoreCase);
            Assert.True(string.IsNullOrWhiteSpace(script.Groups["body"].Value), $"inline script: {script.Value}");
        }
        Assert.False(StyleElement().IsMatch(index), "index.html has a <style> element");
        Assert.False(InlineAttribute().IsMatch(index), "index.html has a style= or on...= attribute");
    }

    [WebBuildFact]
    public async Task Every_file_the_page_refers_to_exists_and_is_served()
    {
        using var client = Client();
        var references = Reference().Matches(Index()).Select(m => m.Groups["url"].Value).ToList();
        Assert.Contains(references, r => r.EndsWith(".js", StringComparison.Ordinal));
        Assert.Contains(references, r => r.EndsWith(".css", StringComparison.Ordinal));

        var styleSheets = new List<string>();
        foreach (var reference in references)
        {
            // Same origin only: the policy allows nothing else.
            Assert.StartsWith("/", reference, StringComparison.Ordinal);
            Assert.False(reference.StartsWith("//", StringComparison.Ordinal), $"{reference} is on another origin");
            Assert.True(File.Exists(Path.Combine(Build(), reference.TrimStart('/'))), $"{reference} is not in the build");

            using var response = await client.GetAsync(reference);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{reference}: {(int)response.StatusCode}");
            if (reference.EndsWith(".css", StringComparison.Ordinal))
                styleSheets.Add(await response.Content.ReadAsStringAsync());
        }

        // Files the style sheets load (fonts, images) are in the build too; data: URIs are images the policy allows.
        foreach (var url in styleSheets.SelectMany(css => CssUrl().Matches(css)).Select(m => m.Groups["url"].Value))
        {
            if (url.StartsWith("data:", StringComparison.Ordinal) || url.StartsWith('#'))
                continue;
            Assert.StartsWith("/", url, StringComparison.Ordinal);
            using var response = await client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{url} (from a style sheet): {(int)response.StatusCode}");
        }
    }

    [WebBuildFact]
    public async Task App_routes_serve_the_build_with_the_policy()
    {
        using var client = Client();

        foreach (var path in new[] { "/", "/sign-in", "/dealers/00000000-0000-4000-8000-000000000001/texting" })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(Csp, string.Join(", ", response.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal(Index(), await response.Content.ReadAsStringAsync());
        }
    }
}

/// <summary>
/// Runs a test only when the staff console has been built: <c>index.html</c> in <see cref="BuildDirectory"/>. Skipped otherwise, with the
/// command that builds it, so <c>dotnet test</c> works on a machine that has not built the web app. With <see cref="RequireVariable"/>
/// set to <c>1</c> (a gate that has just built the app) it is never skipped, so a missing build fails.
/// </summary>
public sealed class WebBuildFactAttribute : FactAttribute
{
    /// <summary>Optional: the build to check, instead of <c>src/DealerPlatform.Api/wwwroot</c>.</summary>
    public const string Variable = "DP_WEB_BUILD_DIR";

    /// <summary>Optional: <c>1</c> makes a missing build a failure instead of a skip.</summary>
    public const string RequireVariable = "DP_REQUIRE_WEB_BUILD";

    public WebBuildFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(RequireVariable) == "1")
            return;
        var directory = BuildDirectory();
        if (directory is null)
            Skip = $"No DealerPlatform.sln above {AppContext.BaseDirectory}, so the staff console build cannot be found (set {Variable} to run it).";
        else if (!File.Exists(Path.Combine(directory, "index.html")))
            Skip = $"No staff console build in {directory}: run `npm run build` in src/DealerPlatform.Web (or set {Variable}) to run it.";
    }

    /// <summary>The build to check, or null when no variable names one and no <c>DealerPlatform.sln</c> is above the test assembly.</summary>
    public static string? BuildDirectory()
    {
        var configured = Environment.GetEnvironmentVariable(Variable);
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DealerPlatform.sln")))
                return Path.Combine(dir.FullName, "src", "DealerPlatform.Api", "wwwroot");
        }
        return null;
    }
}
