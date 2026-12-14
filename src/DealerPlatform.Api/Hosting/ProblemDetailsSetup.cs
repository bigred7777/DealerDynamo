using DealerPlatform.Api.Auth;
using Microsoft.AspNetCore.Diagnostics;

namespace DealerPlatform.Api.Hosting;

/// <summary>RFC 9457 problem details for every error the API returns (<c>application/problem+json</c>), carrying the correlation id.</summary>
public static class ProblemDetailsSetup
{
    /// <summary>
    /// Problem details with the correlation id, and (final fix S2) one answer for a request the framework cannot read: a missing, null or
    /// wrongly typed JSON body, a query or route value of the wrong type, or a body Kestrel refuses. Route handlers throw on such a request
    /// in every environment (<see cref="RouteHandlerOptions.ThrowOnBadRequest"/>), and <see cref="BadRequestExceptionHandler"/> answers it.
    /// </summary>
    public static IServiceCollection AddPlatformProblemDetails(this IServiceCollection services)
    {
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.AddExceptionHandler<BadRequestExceptionHandler>();
        return services.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
        {
            var request = c.HttpContext.RequestServices.GetService<RequestTenantContext>();
            if (request is { CorrelationId: var id } && id != Guid.Empty)
                c.ProblemDetails.Extensions["correlationId"] = id.ToString("D");
        });
    }

    /// <summary>Unhandled exceptions become a bare 500 problem: no exception text, stack or inner detail reaches the caller.</summary>
    public static WebApplication UsePlatformExceptionHandler(this WebApplication app)
    {
        app.UseExceptionHandler(new ExceptionHandlerOptions
        {
            ExceptionHandler = context => IsImpersonationWrite(context.Features.Get<IExceptionHandlerFeature>()?.Error)
                ? Problems.WriteAsync(context, StatusCodes.Status403Forbidden, ProblemTypes.Forbidden, "Impersonation is read-only.")
                : Problems.Result(StatusCodes.Status500InternalServerError, ProblemTypes.ServerError, "An unexpected error occurred.")
                    .ExecuteAsync(context),
        });
        // Bodiless error statuses (unmatched route, wrong method) still answer with a problem document.
        app.UseStatusCodePages(context =>
        {
            var status = context.HttpContext.Response.StatusCode;
            return status == StatusCodes.Status404NotFound
                ? Problems.WriteAsync(context.HttpContext, status, ProblemTypes.NotFound, "The resource was not found.")
                : TypedResults.Problem(statusCode: status).ExecuteAsync(context.HttpContext);
        });
        return app;
    }

    /// <summary>A write refused by <see cref="ImpersonationWriteGuard"/>, possibly wrapped by EF.</summary>
    private static bool IsImpersonationWrite(Exception? error)
    {
        for (var e = error; e is not null; e = e.InnerException)
            if (e is ImpersonationReadOnlyException)
                return true;
        return false;
    }
}

/// <summary>
/// Final fix S2: a <see cref="BadHttpRequestException"/> (the framework could not read the request) answers its own 4xx status, else 400, as
/// a <c>validation-failed</c> problem (a 413 as <c>payload-too-large</c>) with a fixed detail. The exception's message names parameters and
/// types and is never echoed; nothing was handled, so nothing was written. Handled here, it is not logged as an unhandled error.
/// </summary>
public sealed class BadRequestExceptionHandler : IExceptionHandler
{
    /// <summary>The detail of every such answer: fixed, whatever the exception says.</summary>
    public const string Detail = "The request could not be read. Check that its body is the expected JSON and its parameters have the expected types.";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (exception is not BadHttpRequestException bad)
            return false;
        var status = bad.StatusCode is >= 400 and < 500 ? bad.StatusCode : StatusCodes.Status400BadRequest;
        var result = status == StatusCodes.Status413PayloadTooLarge
            ? Problems.Result(status, ProblemTypes.PayloadTooLarge, "The body is too large.", Detail)
            : Problems.Result(status, ProblemTypes.ValidationFailed, "The request is not valid.", Detail);
        await result.ExecuteAsync(httpContext);
        return true;
    }
}

/// <summary>Builds the API's problem responses.</summary>
public static class Problems
{
    public static IResult Result(int status, string type, string title, string? detail = null, IDictionary<string, object?>? extensions = null) =>
        TypedResults.Problem(statusCode: status, type: type, title: title, detail: detail, extensions: extensions);

    public static Task WriteAsync(HttpContext context, int status, string type, string title, string? detail = null) =>
        Result(status, type, title, detail).ExecuteAsync(context);

    public static IResult Validation(string detail) =>
        Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.", detail);
}
