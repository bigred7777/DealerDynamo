using System.Net;
using System.Text.Json;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Plan 6 Task 1: the API serves the staff web app's build (<c>wwwroot</c>) and answers <c>index.html</c> for app routes (GET/HEAD, no endpoint
/// matched, not under a reserved prefix), anonymously and without tenant resolution or cookies, with the HTML security headers; reserved-prefix
/// paths keep their answers. The web root is a temporary directory outside the repository holding a tiny <c>index.html</c> and one fingerprinted asset.
/// </summary>
[Collection("platform")]
public sealed class SpaHostingTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string Csp =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    private const string IndexMarker = "spa-index-marker";
    private const string AssetMarker = "spa-asset-marker";
    private const string SecretMarker = "outside-web-root-secret";
    private const string Asset = "/assets/app-abc123.js";

    private static readonly Uri Base = new("https://localhost");

    private readonly ApiFactory _api = new(platform);
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("dp-spa-");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _api.DisposeAsync();
        _temp.Delete(recursive: true);
    }

    /// <summary>A host whose web root is <c>{temp}/wwwroot</c> with the build files; <c>{temp}/secret.txt</c> sits just outside it.</summary>
    private WebApplicationFactory<ApiEntryPoint> SpaHost()
    {
        var root = Path.Combine(_temp.FullName, "wwwroot");
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        File.WriteAllText(Path.Combine(root, "index.html"), $"<!doctype html><html><head><title>t</title></head><body>{IndexMarker}</body></html>");
        File.WriteAllText(Path.Combine(root, "assets", "app-abc123.js"), $"console.log('{AssetMarker}');");
        File.WriteAllText(Path.Combine(root, "assets", "app-abc123.js.map"), "{\"version\":3,\"sources\":[\"src/secret.ts\"]}");
        File.WriteAllText(Path.Combine(root, "assets", ".hidden.js"), "hidden");
        File.WriteAllText(Path.Combine(root, ".env"), "KEY=value");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, ".git", "config"), "[core]");
        File.WriteAllText(Path.Combine(_temp.FullName, "secret.txt"), SecretMarker);
        return _api.WithWebHostBuilder(b => b.UseWebRoot(root));
    }

    private static HttpClient Client(WebApplicationFactory<ApiEntryPoint> host) =>
        host.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = Base, AllowAutoRedirect = false, HandleCookies = false });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? cookie = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (cookie is not null)
            request.Headers.Add("Cookie", cookie);
        return await client.SendAsync(request);
    }

    private static async Task AssertIndexAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"expected 200, got {(int)response.StatusCode}: {body}");
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains(IndexMarker, body, StringComparison.Ordinal);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode}: {body}");
        Assert.Equal(OpenApiSetup.ProblemJson, response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain(IndexMarker, body, StringComparison.Ordinal);
        Assert.False(response.Headers.Contains("Content-Security-Policy"));
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values)
        : response.Content.Headers.TryGetValues(name, out var content) ? string.Join(", ", content) : null;

    /// <summary>
    /// The test host's web root is its own temporary directory and nothing else: the API project's static web assets manifest (which lists
    /// a local build in <c>src/DealerPlatform.Api/wwwroot</c>, or a stale one) is never layered over it. Holds whether or not that build exists.
    /// </summary>
    [Fact]
    public void Web_root_is_only_the_test_directory()
    {
        var host = SpaHost();
        var environment = host.Services.GetRequiredService<IWebHostEnvironment>();
        var root = Path.Combine(_temp.FullName, "wwwroot");

        Assert.Equal(Path.GetFullPath(root), Path.GetFullPath(environment.WebRootPath));
        var files = Assert.IsType<PhysicalFileProvider>(environment.WebRootFileProvider);
        Assert.Equal(Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), files.Root.TrimEnd(Path.DirectorySeparatorChar));

        var index = files.GetFileInfo("index.html");
        Assert.True(index.Exists);
        using var reader = new StreamReader(index.CreateReadStream());
        Assert.Contains(IndexMarker, reader.ReadToEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unknown_app_path_serves_index_html_anonymously()
    {
        using var client = Client(SpaHost());

        await AssertIndexAsync(await SendAsync(client, HttpMethod.Get, "/dealers/123"));
        await AssertIndexAsync(await SendAsync(client, HttpMethod.Get, "/"));
        await AssertIndexAsync(await SendAsync(client, HttpMethod.Get, "/dealers/123?tab=users&q=spa-query-secret"));

        using var head = await SendAsync(client, HttpMethod.Head, "/dealers/123");
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("text/html", head.Content.Headers.ContentType?.MediaType);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());

        // The request log names the path, never the query string.
        Assert.Contains(_api.Logs.Entries, e => e.Message.Contains("/dealers/123", StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains("spa-query-secret", StringComparison.Ordinal));
    }

    /// <summary>Before this task (measured): an unknown path under these prefixes answered 401 problem details anonymously; /hubs 403 (origin check).</summary>
    [Theory]
    [InlineData("/api/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/ops/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/openapi/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/intake/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/webhooks/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/u/zzz/more", HttpStatusCode.Unauthorized)]
    [InlineData("/health/zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/hubs/zzz", HttpStatusCode.Forbidden)]
    [InlineData("/API/Zzz", HttpStatusCode.Unauthorized)]
    [InlineData("/api/assets/app.js", HttpStatusCode.Unauthorized)]
    public async Task Reserved_prefixes_never_fall_back_to_html(string path, HttpStatusCode status)
    {
        using var client = Client(SpaHost());

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, path), status);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Head, path), status);
    }

    [Fact]
    public async Task Index_is_not_cached_and_assets_are_immutable()
    {
        using var client = Client(SpaHost());

        using var index = await SendAsync(client, HttpMethod.Get, "/dealers/123");
        Assert.Equal("no-cache", Header(index, "Cache-Control"));
        using var direct = await SendAsync(client, HttpMethod.Get, "/index.html");
        await AssertIndexAsync(direct);
        Assert.Equal("no-cache", Header(direct, "Cache-Control"));

        using var asset = await SendAsync(client, HttpMethod.Get, Asset);
        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal("text/javascript", asset.Content.Headers.ContentType?.MediaType);
        Assert.Contains(AssetMarker, await asset.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal("public, max-age=31536000, immutable", Header(asset, "Cache-Control"));
    }

    [Fact]
    public async Task Html_carries_the_security_headers()
    {
        using var client = Client(SpaHost());

        foreach (var path in new[] { "/dealers/123", "/index.html", "/" })
        {
            using var response = await SendAsync(client, HttpMethod.Get, path);
            await AssertIndexAsync(response);
            Assert.Equal(Csp, Header(response, "Content-Security-Policy"));
            Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
            Assert.Equal("no-referrer", Header(response, "Referrer-Policy"));
        }
    }

    [Fact]
    public async Task Api_responses_carry_nosniff()
    {
        using var client = Client(SpaHost());

        foreach (var (path, status) in new[] { ("/health/live", HttpStatusCode.OK), ("/api/me", HttpStatusCode.Unauthorized), ("/ops/me", HttpStatusCode.Unauthorized) })
        {
            using var response = await SendAsync(client, HttpMethod.Get, path);
            Assert.Equal(status, response.StatusCode);
            Assert.Equal("nosniff", Header(response, "X-Content-Type-Options"));
            Assert.Null(Header(response, "Content-Security-Policy"));
            Assert.Null(Header(response, "Referrer-Policy"));
        }
    }

    [Fact]
    public async Task Non_get_to_an_app_path_is_not_served()
    {
        using var client = Client(SpaHost());

        // Before this task: 401 problem details for any method; unchanged.
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch, HttpMethod.Options })
        {
            await AssertProblemAsync(await SendAsync(client, method, "/dealers"), HttpStatusCode.Unauthorized);
            await AssertProblemAsync(await SendAsync(client, method, "/index.html"), HttpStatusCode.Unauthorized);
        }
    }

    [Fact]
    public async Task Without_a_build_anonymous_requests_get_401_and_signed_in_app_paths_get_404_problem_details()
    {
        var missing = Path.Combine(_temp.FullName, "no-such-wwwroot");
        var host = _api.WithWebHostBuilder(b => b.UseWebRoot(missing));
        using var client = Client(host);

        // Without a build every path answers as before this task: anonymous, the fallback policy's 401 ...
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/health/live")).StatusCode);
        foreach (var path in new[] { "/dealers/123", "/", Asset, "/api/me" })
            await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, path), HttpStatusCode.Unauthorized);

        // ... and for a signed-in tenant user, 404 problem details for an app path or a file (an API path is still the API).
        var cookies = new CookieContainer();
        var tenantId = (await TestData.SeedTenantAsync(platform.Sql, "Spa " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        await TestSignIn.CreateAsync(platform.Sql, () => host.CreateDefaultClient(Base, new CookieContainerHandler(cookies)), tenantId, _api.Time);
        var cookie = cookies.GetCookieHeader(Base);
        foreach (var path in new[] { "/dealers/123", "/", Asset })
            await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, path, cookie), HttpStatusCode.NotFound);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/me", cookie)).StatusCode);

        // The host creates an explicitly configured web root that is missing (empty): still no build in it. The default test host
        // (ApiFactory pins an empty web root) runs every other API test the same way.
        Assert.False(File.Exists(Path.Combine(missing, "index.html")));
    }

    [Fact]
    public async Task Existing_anonymous_and_authenticated_routes_are_unchanged()
    {
        var host = SpaHost();
        using var client = Client(host);

        using var live = await SendAsync(client, HttpMethod.Get, "/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("application/json", live.Content.Headers.ContentType?.MediaType);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/me"), HttpStatusCode.Unauthorized);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/ops/me"), HttpStatusCode.Unauthorized);
        using var openApi = await SendAsync(client, HttpMethod.Get, OpenApiSetup.DocumentPath);
        Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        Assert.Equal("application/json", openApi.Content.Headers.ContentType?.MediaType);

        // A signed-in tenant user: their routes work, an unknown API path is still 404 problem details, an app path is the app.
        var cookies = new CookieContainer();
        var tenantId = (await TestData.SeedTenantAsync(platform.Sql, "Spa " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        await TestSignIn.CreateAsync(platform.Sql, () => host.CreateDefaultClient(Base, new CookieContainerHandler(cookies)), tenantId, _api.Time);
        var cookie = cookies.GetCookieHeader(Base);

        Assert.Equal(HttpStatusCode.OK, (await SendAsync(client, HttpMethod.Get, "/api/me", cookie)).StatusCode);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/api/zzz", cookie), HttpStatusCode.NotFound);
        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, "/ops/me", cookie), HttpStatusCode.Forbidden);
        await AssertIndexAsync(await SendAsync(client, HttpMethod.Get, "/dealers/123", cookie));
    }

    [Theory]
    [InlineData("/assets/missing.js")]
    [InlineData("/favicon.ico")]
    [InlineData("/dealers/report.json")]
    [InlineData("/robots.txt")]
    public async Task Path_with_extension_that_is_missing_is_404_not_html(string path)
    {
        using var client = Client(SpaHost());

        await AssertProblemAsync(await SendAsync(client, HttpMethod.Get, path), HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/assets/app-abc123.js.map")]
    [InlineData("/assets/APP-ABC123.JS.MAP")]
    [InlineData("/.env")]
    [InlineData("/assets/.hidden.js")]
    [InlineData("/.git/config")]
    [InlineData("/.git")]
    [InlineData("/..%2Fsecret.txt")]
    [InlineData("/assets/..%2F..%2Fsecret.txt")]
    [InlineData("/assets%5C..%5C..%5Csecret.txt")]
    [InlineData("/assets/app-abc123.js.map.")]
    [InlineData("/assets/app-abc123.js.map%20")]
    public async Task Source_maps_and_dotfiles_are_not_served(string path)
    {
        using var client = Client(SpaHost());

        using var response = await SendAsync(client, HttpMethod.Get, path);
        var body = await response.Content.ReadAsStringAsync();
        await AssertProblemAsync(response, HttpStatusCode.NotFound);
        Assert.DoesNotContain(SecretMarker, body, StringComparison.Ordinal);
        Assert.DoesNotContain("sources", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Segment_matching_of_reserved_prefixes()
    {
        using var client = Client(SpaHost());

        foreach (var path in new[] { "/apiary", "/apiary/x", "/opsroom", "/users", "/hubsx", "/healthy", "/webhooksx", "/intakes", "/openapix" })
            await AssertIndexAsync(await SendAsync(client, HttpMethod.Get, path));
        foreach (var path in new[] { "/api", "/api/", "/u", "/ops", "/hubs" })
        {
            using var response = await SendAsync(client, HttpMethod.Get, path);
            Assert.NotEqual("text/html", response.Content.Headers.ContentType?.MediaType);
            Assert.DoesNotContain(IndexMarker, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Fallback_sets_no_cookies()
    {
        var host = SpaHost();
        using var client = Client(host);

        using (var anonymous = await SendAsync(client, HttpMethod.Get, "/dealers/123", "__Host-dp=not-a-session; other=1"))
        {
            await AssertIndexAsync(anonymous);
            Assert.False(anonymous.Headers.Contains("Set-Cookie"));
        }

        // A signed-in user past the session's half-life: any request through authentication renews the sliding cookie. The app's
        // responses (index and assets) never run authentication, so they never carry it, even when cacheable by a shared cache.
        var cookies = new CookieContainer();
        var tenantId = (await TestData.SeedTenantAsync(platform.Sql, "Spa " + Guid.NewGuid().ToString("N")[..10])).TenantId;
        await TestSignIn.CreateAsync(platform.Sql, () => host.CreateDefaultClient(Base, new CookieContainerHandler(cookies)), tenantId, _api.Time);
        var cookie = cookies.GetCookieHeader(Base);
        _api.Time.Advance(TimeSpan.FromHours(5));

        foreach (var path in new[] { "/dealers/123", "/index.html", Asset })
        {
            using var response = await SendAsync(client, HttpMethod.Get, path, cookie);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"), $"{path} set a cookie");
        }
        // Control: the same cookie on an API route is renewed (so the assertions above can see a cookie when one is set).
        using var api = await SendAsync(client, HttpMethod.Get, "/api/me", cookie);
        Assert.Equal(HttpStatusCode.OK, api.StatusCode);
        Assert.Contains(api.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-dp=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fallback_is_not_in_the_openapi_document()
    {
        var host = SpaHost();
        using var client = Client(host);

        using var response = await SendAsync(client, HttpMethod.Get, OpenApiSetup.DocumentPath);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var paths = root.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.NotEmpty(paths);
        // CRM daily work Task 1: a path is documented when it is allow-listed or its route is marked Documented() (the CRM operations).
        var marked = host.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>().Endpoints
            .OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<DocumentedOperationMetadata>() is not null)
            .Select(e => "/" + System.Text.RegularExpressions.Regex.Replace(e.RoutePattern.RawText!.Trim('/'), @"\{([A-Za-z0-9_]+)(:[^}]*)?\}", "{$1}"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(marked);
        Assert.All(paths, p => Assert.True(OpenApiSetup.IsDocumented(p) || marked.Contains(p), $"{p} is documented but neither allow-listed nor marked"));
        Assert.DoesNotContain(paths, p => p.Contains('*', StringComparison.Ordinal) || p == "/" || p.Contains("index", StringComparison.OrdinalIgnoreCase));
    }
}
