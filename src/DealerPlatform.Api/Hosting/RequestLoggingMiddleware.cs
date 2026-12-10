using System.Diagnostics;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// The API's request log (Plan 4 Task 15, carried requirement 3): one Information line per request, <c>HTTP {Method} {Path} responded
/// {StatusCode} in {ElapsedMs} ms</c>, where the path never carries a secret: the segment that is a bearer secret is replaced by
/// <see cref="Redacted"/> on the public routes that put one in the path:
/// <list type="bullet">
/// <item><c>/webhooks/twilio/{routeKey}/…</c> and <c>/webhooks/sendgrid/{routeKey}/…</c> (provider webhook route keys, spec 7.4);</item>
/// <item><c>/intake/adf/{token}</c> (lead intake tokens) and <c>/u/{token}</c> (unsubscribe tokens).</item>
/// </list>
/// The query string, headers, client IP and body are never logged. Registered first in the pipeline, so it times the whole request and sees
/// the final status (500 when an exception escapes).
/// <para>
/// ASP.NET Core's own request logs cannot be redacted this way: <c>Microsoft.AspNetCore.Hosting.Diagnostics</c> writes "Request starting
/// {path}" before any middleware runs and opens a <c>RequestPath</c> log scope that every log line of the request carries. So the API turns that
/// category off in code (<see cref="DisableRawRequestPathLogging"/>), whatever the configuration says, together with the route matcher's and
/// Kestrel's Debug lines that quote the path (<see cref="RawPathCategories"/>); this middleware replaces the request log. The other routing and
/// endpoint logs name the route pattern (<c>{routeKey}</c>), never its value.
/// </para>
/// </summary>
public sealed partial class RequestLoggingMiddleware(RequestDelegate next, ILogger<RequestLoggingMiddleware> logger)
{
    /// <summary>What a secret path segment is logged as.</summary>
    public const string Redacted = "{redacted}";

    /// <summary>The ASP.NET Core category that logs (and scopes) the raw request path.</summary>
    public const string HostingDiagnosticsCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    /// <summary>Route prefixes (segments, case-insensitive) whose next segment is a bearer secret.</summary>
    private static readonly string[][] SecretAfter =
    [
        ["webhooks", "twilio"],
        ["webhooks", "sendgrid"],
        ["intake", "adf"],
        ["u"],
    ];

    public async Task InvokeAsync(HttpContext context)
    {
        var started = Stopwatch.GetTimestamp();
        var status = 500;
        try
        {
            await next(context);
            status = context.Response.StatusCode;
        }
        finally
        {
            if (logger.IsEnabled(LogLevel.Information))
                LogRequest(logger, context.Request.Method, Redact(context.Request.PathBase.Add(context.Request.Path)), status,
                    (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>The path to log: the secret segment of <see cref="SecretAfter"/> routes replaced by <see cref="Redacted"/>; other paths unchanged.</summary>
    public static string Redact(PathString path)
    {
        var value = path.Value;
        if (string.IsNullOrEmpty(value))
            return "/";
        var segments = value.Split('/');
        // segments[0] is the empty string before the leading slash.
        foreach (var prefix in SecretAfter)
        {
            if (segments.Length <= prefix.Length + 1)
                continue;
            var matches = true;
            for (var i = 0; i < prefix.Length && matches; i++)
                matches = string.Equals(segments[i + 1], prefix[i], StringComparison.OrdinalIgnoreCase);
            if (!matches)
                continue;
            segments[prefix.Length + 1] = Redacted;
            return string.Join('/', segments);
        }

        return value;
    }

    /// <summary>
    /// ASP.NET Core categories that write the raw request path, and the lowest level each may log at here: the hosting diagnostics never (its
    /// "Request starting" line and its <c>RequestPath</c> scope), the route matcher and Kestrel's bad-request log only from Information up (their
    /// Debug lines quote the path or the request target).
    /// </summary>
    public static readonly IReadOnlyList<(string Category, LogLevel Minimum)> RawPathCategories =
    [
        (HostingDiagnosticsCategory, LogLevel.None),
        ("Microsoft.AspNetCore.Routing.Matching", LogLevel.Information),
        ("Microsoft.AspNetCore.Server.Kestrel.BadRequests", LogLevel.Information),
    ];

    /// <summary>
    /// Applies <see cref="RawPathCategories"/> for every provider, added after the configuration's rules so they win over a configured level for
    /// those categories (appsettings.json also turns the hosting diagnostics off).
    /// </summary>
    public static ILoggingBuilder DisableRawRequestPathLogging(ILoggingBuilder logging)
    {
        ArgumentNullException.ThrowIfNull(logging);
        foreach (var (category, minimum) in RawPathCategories)
        {
            // Provider-less, and for the console and OpenTelemetry (Plan 5 Task 1) providers by type (a provider-specific configured rule
            // would beat a provider-less one).
            logging.AddFilter(category, minimum);
            logging.AddFilter<Microsoft.Extensions.Logging.Console.ConsoleLoggerProvider>(category, minimum);
            logging.AddFilter<OpenTelemetry.Logs.OpenTelemetryLoggerProvider>(category, minimum);
        }

        return logging;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "HTTP {Method} {Path} responded {StatusCode} in {ElapsedMs} ms")]
    private static partial void LogRequest(ILogger logger, string method, string path, int statusCode, long elapsedMs);
}
