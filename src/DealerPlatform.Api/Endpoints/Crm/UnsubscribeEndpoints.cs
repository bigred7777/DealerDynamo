using DealerPlatform.Api.Auth;
using DealerPlatform.Crm.Campaigns;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// The public unsubscribe link of marketing email (Plan 3 Task 16): <c>GET /u/{token}</c> (the link in the footer) and
/// <c>POST /u/{token}</c> (RFC 8058 one-click, what mail clients send for <c>List-Unsubscribe-Post</c>). Both are
/// <see cref="TenantResolutionExtensions.PublicIngress"/>: anonymous, no tenant from the caller, no antiforgery. Rate limiting is deferred.
/// <list type="bullet">
/// <item>The token (<see cref="UnsubscribeTokens"/>) names the tenant and the <c>crm.CustomerEmail</c> row; a bad, tampered or
/// unknown-version token is a 400 page.</item>
/// <item>A valid one opts the address out (<see cref="UnsubscribeService"/>, idempotent) on a context opened as the token's tenant and
/// answers 200 with a plain confirmation page. A row that no longer exists gets the same page (never 404), so the link does not reveal
/// whether it does.</item>
/// <item>Pages carry no personal data, are not cached or indexed, and send no referrer (the URL is a bearer token). The token is never logged.</item>
/// </list>
/// </summary>
public static class UnsubscribeEndpoints
{
    public const string Path = "/u/{token}";

    private const string Confirmation = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="robots" content="noindex">
        <title>Unsubscribed</title></head>
        <body style="font-family:sans-serif;max-width:32rem;margin:3rem auto;padding:0 1rem">
        <h1>You have been unsubscribed</h1>
        <p>You will no longer receive marketing email at this address from this dealership. It can take a moment for every system to catch up.</p>
        </body></html>
        """;

    private const string Invalid = """
        <!DOCTYPE html>
        <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="robots" content="noindex">
        <title>Link not valid</title></head>
        <body style="font-family:sans-serif;max-width:32rem;margin:3rem auto;padding:0 1rem">
        <h1>This unsubscribe link is not valid</h1>
        <p>The link may have been cut short or changed. Please use the unsubscribe link from the email exactly as it was sent, or reply to the email to ask to be removed.</p>
        </body></html>
        """;

    public static IEndpointRouteBuilder MapUnsubscribeEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(Path, HandleAsync).PublicIngress();
        app.MapPost(Path, HandleAsync).PublicIngress().DisableAntiforgery();
        return app;
    }

    private static async Task<IResult> HandleAsync(
        string token, HttpContext context, UnsubscribeTokens tokens, UnsubscribeService unsubscribe, InboundRouting routing, RequestTenantContext request)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers["X-Robots-Tag"] = "noindex";
        if (!tokens.TryVerify(token, out var tenantId, out var customerEmailId))
            return Page(Invalid, StatusCodes.Status400BadRequest);

        await using var db = routing.ForTenant(tenantId, request);
        // Not the request's token: once the opt-out has started it is finished, even if the client goes away.
        await unsubscribe.OptOutAsync(db, customerEmailId, CancellationToken.None);
        return Page(Confirmation, StatusCodes.Status200OK);
    }

    private static IResult Page(string html, int status) => TypedResults.Content(html, "text/html; charset=utf-8", statusCode: status);
}
