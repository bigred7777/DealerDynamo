using Microsoft.Net.Http.Headers;

namespace DealerPlatform.Api.Hosting;

/// <summary>
/// Optimistic concurrency over the row's <c>RowVersion</c> (global constraint): reads answer <c>ETag: "&lt;base64 RowVersion&gt;"</c>;
/// updates must send it back as <c>If-Match</c>. A missing header is 428; a header that is not exactly one strong ETag of that form
/// (a weak <c>W/</c> tag, <c>*</c>, a list, bad base64) or that names another version is 412. The caller also sets the entity's
/// original RowVersion to the sent value, so a write that races between the check and the save fails in the database (EF's
/// concurrency check) and is answered 412 too.
/// </summary>
public static class IfMatch
{
    public static string ETag(byte[] rowVersion) => "\"" + Convert.ToBase64String(rowVersion) + "\"";

    /// <summary>Sets the response's ETag header for <paramref name="rowVersion"/>.</summary>
    public static void SetETag(HttpResponse response, byte[] rowVersion) => response.Headers[HeaderNames.ETag] = ETag(rowVersion);

    /// <summary>The RowVersion the client claims to hold, or the 428/412 problem to answer instead.</summary>
    public static bool TryRead(HttpRequest request, out byte[] rowVersion, out IResult? problem)
    {
        rowVersion = [];
        var values = request.Headers[HeaderNames.IfMatch];
        if (values.Count == 0 || values.All(string.IsNullOrWhiteSpace))
        {
            problem = Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
                "This update needs an If-Match header.", "Send the ETag from your last read of this resource as If-Match.");
            return false;
        }

        var value = values.Count == 1 ? values[0]!.Trim() : "";
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            var buffer = new byte[value.Length];
            if (Convert.TryFromBase64String(value[1..^1], buffer, out var written) && written > 0)
            {
                rowVersion = buffer[..written];
                problem = null;
                return true;
            }
        }

        problem = Stale();
        return false;
    }

    /// <summary>412: the client's copy is not the current version.</summary>
    public static IResult Stale() =>
        Problems.Result(StatusCodes.Status412PreconditionFailed, ProblemTypes.PreconditionFailed,
            "The resource was changed by someone else.", "Read it again and reapply your change.");
}
