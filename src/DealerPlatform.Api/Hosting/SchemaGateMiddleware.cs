using DealerPlatform.Security.People;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// While the database's schema is not verified (it could not be reached at start-up, see <c>SchemaStartupCheck</c>), every request but the two
/// health routes is answered 503 <c>service-unavailable</c>: no request ever runs against a schema this build has not checked.
/// </summary>
public sealed class SchemaGateMiddleware(RequestDelegate next, SchemaGate gate)
{
    /// <summary>The <c>Retry-After</c> of the 503, in seconds: how often the check asks the database again.</summary>
    public const string RetryAfterSeconds = "5";

    public Task InvokeAsync(HttpContext context)
    {
        if (gate.IsCurrent || context.Request.Path == "/health/live" || context.Request.Path == "/health/ready")
            return next(context);
        context.Response.Headers.RetryAfter = RetryAfterSeconds;
        context.Response.Headers.CacheControl = "no-store";
        return Problems.WriteAsync(context, StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable,
            KeyUnavailableExceptionHandler.Title, KeyUnavailableExceptionHandler.Detail);
    }
}
