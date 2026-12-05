using DealerPlatform.Api.Hosting;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Api.Realtime;

/// <summary>
/// Cross-site WebSocket hijacking guard for <c>/hubs/*</c>: the WebSocket handshake carries the sign-in cookie and is a GET (so
/// antiforgery does not apply), and browsers always send <c>Origin</c> on it. A request without exactly one allowed
/// <c>Origin</c> (<see cref="RealtimeOptions.AllowedOrigins"/>; same origin when empty) gets 403 <c>forbidden</c> before
/// authentication or tenant resolution run. Non-browser callers cannot ride a user's cookie, and must send an allowed Origin too.
/// </summary>
public sealed partial class HubOriginMiddleware(RequestDelegate next, IOptions<RealtimeOptions> options, ILogger<HubOriginMiddleware> logger)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments(RealtimeSetup.HubsPrefix, StringComparison.OrdinalIgnoreCase))
            return next(context);

        var origin = context.Request.Headers.Origin;
        if (origin.Count == 1 && IsAllowed(origin[0], context.Request))
            return next(context);

        LogRefused(logger);
        return Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "The origin is not allowed to open this hub.");
    }

    private bool IsAllowed(string? origin, HttpRequest request)
    {
        if (string.IsNullOrEmpty(origin))
            return false;
        var allowed = options.Value.AllowedOrigins;
        if (allowed.Length == 0)
            return string.Equals(origin, $"{request.Scheme}://{request.Host.Value}", StringComparison.OrdinalIgnoreCase);
        return allowed.Any(a => string.Equals(origin, a.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
    }

    // The origin itself is caller-controlled text: not logged.
    [LoggerMessage(Level = LogLevel.Warning, Message = "Hub connection refused: origin not allowed")]
    private static partial void LogRefused(ILogger logger);
}
