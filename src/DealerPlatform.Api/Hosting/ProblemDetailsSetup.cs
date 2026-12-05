using DealerPlatform.Api.Auth;
using Microsoft.AspNetCore.Diagnostics;

namespace DealerPlatform.Api.Hosting;

/// <summary>RFC 9457 problem details for every error the API returns (<c>application/problem+json</c>), carrying the correlation id.</summary>
public static class ProblemDetailsSetup
{
    public static IServiceCollection AddPlatformProblemDetails(this IServiceCollection services) =>
        services.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
        {
            var request = c.HttpContext.RequestServices.GetService<RequestTenantContext>();
            if (request is { CorrelationId: var id } && id != Guid.Empty)
                c.ProblemDetails.Extensions["correlationId"] = id.ToString("D");
        });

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
