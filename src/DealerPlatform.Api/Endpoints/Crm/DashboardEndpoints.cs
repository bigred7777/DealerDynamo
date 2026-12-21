using System.Globalization;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Reporting;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>GET /api/crm/dashboard?rooftopId=&amp;from=&amp;to=</c> (<c>report.read</c>, Plan 3 Task 17): the manager dashboard for one rooftop
/// over rooftop-local dates <c>from..to</c> (<c>yyyy-MM-dd</c>, both inclusive, both required, at most 366 days counted inclusive,
/// within 1900-01-01..9998-12-31; otherwise 400). Definitions: <see cref="CrmDashboardQueries"/>. Reads through the read-only
/// <see cref="ReportingDbContext"/> (<c>ConnectionStrings:Reporting</c> when set, else <c>App</c>; RLS as the request's tenant).
/// <para>
/// <c>rooftopId</c> is a query value, not a route value, so <c>RequirePermission</c> checks "report.read at any rooftop" and the handler
/// checks the exact rooftop with <see cref="IRooftopScope"/>: one outside the caller's <c>report.read</c> rooftops (another tenant's,
/// or none) is 404, not 403. Neither the query nor the result is logged.
/// </para>
/// </summary>
public static class DashboardEndpoints
{
    public const string Permission = "report.read";

    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/crm/dashboard", GetAsync).RequirePermission(Permission)
            .Documented().WithName("getCrmDashboard").WithTags(OpenApiSetup.CrmTag).Produces<CrmDashboard>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your report.read rooftops (problem type not-found).")
            .WithProblem(StatusCodes.Status503ServiceUnavailable,
                "The key that protects people's names cannot be reached right now; try again shortly (problem type service-unavailable).");
        return app;
    }

    private static async Task<IResult> GetAsync(
        string? rooftopId, string? from, string? to, IRooftopScope scope, CrmDashboardQueries dashboard, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Guid.TryParse(rooftopId, out var rooftop))
            errors["rooftopId"] = "Required: a rooftop id.";
        var fromDate = ParseDate(from, "from", errors);
        var toDate = ParseDate(to, "to", errors);
        if (fromDate is { } f && toDate is { } t)
        {
            if (t < f)
                errors["to"] = "Must not be before from.";
            else if (t.DayNumber - f.DayNumber + 1 > CrmDashboardQueries.MaxRangeDays)
                errors["to"] = $"The range may cover at most {CrmDashboardQueries.MaxRangeDays} days.";
        }

        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        if (!scope.AllowedRooftops(Permission).Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");

        return TypedResults.Ok(await dashboard.GetAsync(rooftop, fromDate!.Value, toDate!.Value, ct));
    }

    private static DateOnly? ParseDate(string? value, string name, Dictionary<string, string> errors)
    {
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            && date >= CrmDashboardQueries.MinDate && date <= CrmDashboardQueries.MaxDate)
            return date;
        errors[name] = $"Required: a date (yyyy-MM-dd) from {CrmDashboardQueries.MinDate:yyyy-MM-dd} to {CrmDashboardQueries.MaxDate:yyyy-MM-dd}.";
        return null;
    }
}
