using DealerPlatform.Api.Auth;
using DealerPlatform.Security.Encryption;
using Microsoft.AspNetCore.Diagnostics;

namespace DealerPlatform.Api.Hosting;

/// <summary>RFC 9457 problem details for every error the API returns (<c>application/problem+json</c>), carrying the correlation id.</summary>
public static class ProblemDetailsSetup
{
    /// <summary>The title of every 413 answer from the framework's own refusal of a body (see <see cref="PayloadTooLarge"/>).</summary>
    public const string PayloadTooLargeTitle = "The body is too large.";

    /// <summary>The detail of every such 413 answer: fixed, about size only.</summary>
    public const string PayloadTooLargeDetail = "The request body is longer than the server accepts.";

    /// <summary>
    /// The one answer to a body the framework refuses for its size, whichever way the 413 arrives: as a <see cref="BadHttpRequestException"/>
    /// (<see cref="BadRequestExceptionHandler"/>) or as a bare 413 status (the status-code pages). The intake and webhook endpoints answer
    /// their own 413 with a body (naming their own limit), which the status-code pages never replace.
    /// </summary>
    public static IResult PayloadTooLarge() =>
        Problems.Result(StatusCodes.Status413PayloadTooLarge, ProblemTypes.PayloadTooLarge, PayloadTooLargeTitle, PayloadTooLargeDetail);

    /// <summary>
    /// Problem details with the correlation id, and (final fix S2) one answer for a request the framework cannot read: a missing, null or
    /// wrongly typed JSON body, a query or route value of the wrong type, or a body Kestrel refuses. Route handlers throw on such a request
    /// in every environment (<see cref="RouteHandlerOptions.ThrowOnBadRequest"/>), and <see cref="BadRequestExceptionHandler"/> answers it.
    /// </summary>
    public static IServiceCollection AddPlatformProblemDetails(this IServiceCollection services)
    {
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.AddExceptionHandler<BadRequestExceptionHandler>();
        services.AddExceptionHandler<KeyUnavailableExceptionHandler>();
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
        // Bodiless error statuses (unmatched route, wrong method, a body the framework refused for its size) still answer with a problem
        // document. Only a response with no body reaches here: an endpoint's own 413 (intake, webhooks) is never replaced.
        app.UseStatusCodePages(context => StatusCodeProblem(context.HttpContext.Response.StatusCode).ExecuteAsync(context.HttpContext));
        return app;
    }

    /// <summary>The problem a bodiless error status answers with (the status-code pages of <see cref="UsePlatformExceptionHandler"/>).</summary>
    public static IResult StatusCodeProblem(int status) => status switch
    {
        StatusCodes.Status404NotFound => Problems.Result(status, ProblemTypes.NotFound, "The resource was not found."),
        StatusCodes.Status413PayloadTooLarge => PayloadTooLarge(),
        _ => TypedResults.Problem(statusCode: status),
    };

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
/// a <c>validation-failed</c> problem with a fixed detail (a 413 as <see cref="ProblemDetailsSetup.PayloadTooLarge"/>, the same answer as a
/// bare 413). The exception's message names parameters and types and is never echoed; nothing was handled, so nothing was written. Handled
/// here, it is not logged as an unhandled error.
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
            ? ProblemDetailsSetup.PayloadTooLarge()
            : Problems.Result(status, ProblemTypes.ValidationFailed, "The request is not valid.", Detail);
        await result.ExecuteAsync(httpContext);
        return true;
    }
}

/// <summary>
/// People data encryption, Task 2: a key-encryption key that cannot be reached right now (<see cref="KeyEncryptionUnavailableException"/>
/// anywhere in the exception chain: Key Vault unreachable, throttled or refusing) answers 503 <c>service-unavailable</c> instead of 500,
/// because the request may succeed once the key is back; nothing was cached as a bad key (<see cref="DataKeyStore"/>). Every other exception
/// is left to the other handlers. The one log line names only the exception's type: a Key Vault message could name the vault or the key.
/// </summary>
public sealed partial class KeyUnavailableExceptionHandler(ILogger<KeyUnavailableExceptionHandler> logger) : IExceptionHandler
{
    public const string Title = "The service is temporarily unavailable.";
    public const string Detail = "Try again in a moment.";

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (!IsKeyUnavailable(exception))
            return false;
        LogKeyUnavailable(logger, exception.GetType().Name);
        await Problems.Result(StatusCodes.Status503ServiceUnavailable, ProblemTypes.ServiceUnavailable, Title, Detail).ExecuteAsync(httpContext);
        return true;
    }

    /// <summary>Whether <paramref name="exception"/> or any inner exception (aggregates included) is a <see cref="KeyEncryptionUnavailableException"/>.</summary>
    internal static bool IsKeyUnavailable(Exception? exception)
    {
        switch (exception)
        {
            case null:
                return false;
            case KeyEncryptionUnavailableException:
                return true;
            case AggregateException aggregate:
                return aggregate.InnerExceptions.Any(IsKeyUnavailable);
            default:
                return IsKeyUnavailable(exception.InnerException);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A request failed because the key-encryption key could not be used right now ({ExceptionType}); answered 503.")]
    private static partial void LogKeyUnavailable(ILogger logger, string exceptionType);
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
