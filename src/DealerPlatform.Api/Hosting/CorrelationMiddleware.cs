using DealerPlatform.Api.Auth;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Assigns the request's correlation id: the incoming <c>X-Correlation-Id</c> when it is a GUID, otherwise a new one (anything
/// else is dropped, so a caller cannot inject text into headers or logs). Echoes it on the response, records it (and the
/// caller's IP) on <see cref="RequestTenantContext"/> for the audit trail and outbox, and opens the <c>CorrelationId</c> log scope.
/// </summary>
public sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public const string HeaderName = "X-Correlation-Id";

    public async Task InvokeAsync(HttpContext context, RequestTenantContext request)
    {
        var id = context.Request.Headers[HeaderName] is [{ } raw] && Guid.TryParse(raw, out var supplied) && supplied != Guid.Empty
            ? supplied
            : Guid.NewGuid();
        request.CorrelationId = id;
        request.IpAddress = context.Connection.RemoteIpAddress?.ToString();
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[HeaderName] = id.ToString("D");
            return Task.CompletedTask;
        });

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
            await next(context);
    }
}
