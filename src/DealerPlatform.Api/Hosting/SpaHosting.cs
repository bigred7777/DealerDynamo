using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Plan 6 Task 1: the API serves the staff web app's build from its web root (<c>wwwroot</c>, git-ignored, produced by the web build) and answers
/// <c>index.html</c> for the app's client-side routes. <see cref="SpaMiddleware"/> runs right after routing and before the real-time origin
/// check, authentication, tenant resolution, authorization and antiforgery, and acts only on a request that is:
/// <list type="bullet">
/// <item>GET or HEAD;</item>
/// <item>matched no endpoint (every existing route, the hub included, wins);</item>
/// <item>not under a reserved prefix (<see cref="ReservedPrefixes"/>, whole segments, any case: <c>/apiary</c> is an app path, <c>/api</c> and
/// <c>/api/x</c> are not). Reserved paths pass through untouched and keep their answers (401/403/404 problem details, never HTML).</item>
/// </list>
/// Such a request is answered here and never reaches authentication: it is anonymous by construction, carries no tenant, reads no cookie and
/// sets none (so the sliding session cookie is never renewed onto a cacheable response), and runs no antiforgery check. Its answer is:
/// <list type="bullet">
/// <item>a path with a dot-prefixed segment (<c>/.env</c>, <c>/.git/config</c>): 404;</item>
/// <item>a path with a file extension (a dot in its last segment): the file from the web root if it exists, has a known content type and is
/// not a source map (<c>.map</c>), else 404 (a missing script is never answered with HTML). No directory browsing, no default documents;
/// the physical file provider refuses paths that leave the web root, and backslashes, colons and percent signs are refused before it;</item>
/// <item>any other path: <c>index.html</c>.</item>
/// </list>
/// Without a build (no <c>index.html</c> in the web root, or no web root at all: a server run without the app, and the test host) nothing is
/// answered here: every request goes on through authentication and is answered exactly as before (anonymous 401, tenant user 404,
/// operator 403 for a path no route matches). Nothing is checked at startup.
/// 404s are bodiless here and become problem details through the status-code pages, as an unmatched route always has.
/// <c>index.html</c> (and any other file outside <c>/assets</c>) is sent <c>Cache-Control: no-cache</c>; files under <c>/assets</c> carry
/// fingerprinted names and are sent <see cref="AssetCacheControl"/>. Every response served here carries <see cref="ContentSecurityPolicy"/>,
/// <c>X-Content-Type-Options: nosniff</c> and <c>Referrer-Policy: no-referrer</c>; every other response of the API gains
/// <c>X-Content-Type-Options: nosniff</c> only. The request log (<see cref="RequestLoggingMiddleware"/>) names the path as for any request,
/// never the query string.
/// </summary>
public static class SpaHosting
{
    /// <summary>The Content Security Policy of the web app's responses.</summary>
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";

    public const string IndexFile = "index.html";

    /// <summary>Where the build puts fingerprinted files (immutable).</summary>
    public const string AssetsPath = "/assets";

    public const string IndexCacheControl = "no-cache";

    public const string AssetCacheControl = "public, max-age=31536000, immutable";

    /// <summary>The API's own path prefixes (whole segments): never answered with the app, whether or not a route matches.</summary>
    public static readonly IReadOnlyList<string> ReservedPrefixes = ["/api", "/ops", "/openapi", "/intake", "/webhooks", "/u", "/health", "/hubs"];

    private static readonly string[] ReservedSegments = ReservedPrefixes.Select(p => p[1..]).ToArray();

    /// <summary>Serves the web app (see <see cref="SpaHosting"/>). Call right after <c>UseRouting</c>, before authentication.</summary>
    public static WebApplication UsePlatformSpa(this WebApplication app)
    {
        app.UseMiddleware<SpaMiddleware>();
        return app;
    }

    /// <summary>
    /// Whether the path's first segment is a reserved one (any case). Conservative: leading slashes or backslashes are skipped, and the segment
    /// ends at a slash, a backslash or a percent sign (an encoded slash stays encoded in the path), so <c>//api/x</c> and <c>/api%2Fx</c> count.
    /// </summary>
    public static bool IsReserved(PathString path)
    {
        var value = (path.Value ?? "").AsSpan().TrimStart(['/', '\\']);
        var end = value.IndexOfAny('/', '\\', '%');
        var first = end < 0 ? value : value[..end];
        foreach (var segment in ReservedSegments)
            if (first.Equals(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>A segment starting with a dot (<c>/.env</c>, <c>/.git/config</c>, <c>/assets/.hidden.js</c>; <c>..</c> too).</summary>
    internal static bool HasDotSegment(string path) =>
        path.StartsWith('.') || path.Contains("/.", StringComparison.Ordinal) || path.Contains("\\.", StringComparison.Ordinal);

    /// <summary>A file request: the last segment contains a dot (as the <c>nonfile</c> route constraint decides).</summary>
    internal static bool HasExtension(string path) => path[(path.LastIndexOf('/') + 1)..].Contains('.', StringComparison.Ordinal);

    /// <summary>
    /// A file path the web root may serve: no source map, and none of the characters a file path of the build never has (a trailing dot or
    /// space too, which a Windows file system would drop: <c>app.js.map.</c> must not reach <c>app.js.map</c>).
    /// </summary>
    internal static bool IsServableFile(string path) =>
        !path.EndsWith(".map", StringComparison.OrdinalIgnoreCase) && path.IndexOfAny(['\\', ':', '%', '\0']) < 0
        && !path.EndsWith('.') && !path.EndsWith(' ');

    internal static void ApplyHeaders(HttpContext context, bool asset)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = asset ? AssetCacheControl : IndexCacheControl;
        headers.ContentSecurityPolicy = ContentSecurityPolicy;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
    }
}

/// <summary>The web app's static files and <c>index.html</c> fallback, and <c>nosniff</c> on every response (see <see cref="SpaHosting"/>).</summary>
public sealed class SpaMiddleware
{
    private const string IndexPath = "/" + SpaHosting.IndexFile;

    private readonly RequestDelegate _next;
    private readonly IFileProvider _files;
    private readonly StaticFileMiddleware _static;

    public SpaMiddleware(RequestDelegate next, IWebHostEnvironment environment, ILoggerFactory loggerFactory)
    {
        _next = next;
        // NullFileProvider when the web root does not exist at startup (no build); a physical provider sees files deployed into it later.
        _files = environment.WebRootFileProvider;
        _static = new StaticFileMiddleware(NotFound, environment, Options.Create(new StaticFileOptions
        {
            FileProvider = _files,
            ServeUnknownFileTypes = false,
            OnPrepareResponse = c => SpaHosting.ApplyHeaders(c.Context, c.Context.Request.Path.StartsWithSegments(SpaHosting.AssetsPath, StringComparison.OrdinalIgnoreCase)),
        }), loggerFactory);
    }

    public Task InvokeAsync(HttpContext context)
    {
        context.Response.OnStarting(static state =>
        {
            ((HttpResponse)state).Headers.XContentTypeOptions = "nosniff";
            return Task.CompletedTask;
        }, context.Response);

        var request = context.Request;
        if (!(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) || context.GetEndpoint() is not null || SpaHosting.IsReserved(request.Path))
            return _next(context);

        // No build (no index.html in the web root, or no web root at all): the request goes on and is answered exactly as before this
        // middleware existed (anonymous: the fallback policy's 401; a tenant user: 404; an operator: 403).
        if (_files.GetFileInfo(SpaHosting.IndexFile) is not { Exists: true, IsDirectory: false })
            return _next(context);

        var path = request.Path.Value ?? "/";
        if (SpaHosting.HasDotSegment(path))
            return NotFound(context);
        if (SpaHosting.HasExtension(path))
            return SpaHosting.IsServableFile(path) ? _static.Invoke(context) : NotFound(context);
        return IndexAsync(context);
    }

    /// <summary><c>index.html</c> through the static-file middleware (content type, ETag and conditional requests, HEAD), whatever the path was.</summary>
    private async Task IndexAsync(HttpContext context)
    {
        var original = context.Request.Path;
        context.Request.Path = IndexPath;
        try
        {
            await _static.Invoke(context);
        }
        finally
        {
            context.Request.Path = original;
        }
    }

    /// <summary>Bodiless 404: the status-code pages turn it into the API's not-found problem details.</summary>
    private static Task NotFound(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}
