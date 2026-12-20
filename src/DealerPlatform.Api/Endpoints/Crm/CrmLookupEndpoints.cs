using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>A person a lead at a store can be assigned to (<see cref="CrmLookupEndpoints"/>): the id and the name only, never the address.</summary>
public sealed record AssignablePerson(Guid UserId, string DisplayName);

/// <summary>A live lead source of the dealership (<see cref="CrmLookupEndpoints"/>). Cost and provider are not part of it.</summary>
public sealed record LeadSourceOption(Guid Id, string Name, string Category);

/// <summary>A template a person may send from a store on a channel (<see cref="CrmLookupEndpoints"/>), with what the composer shows.</summary>
public sealed record SendingTemplate(Guid Id, string Name, string Channel, string? Subject, string Body);

/// <summary>
/// The CRM screens' look-ups (CRM daily work Task 4, design 6.4, 6.5, 6.9). Store ids are query values, so <c>RequirePermission</c> checks the
/// permission at any store and each handler checks the store itself: a store outside the caller's stores for the permission (another
/// dealership's, one that does not exist, or one where the caller lacks it) is 404, never 403. A missing or malformed store id is 400.
/// Nothing here is logged.
/// <list type="bullet">
/// <item><c>GET /api/crm/assignable-people?rooftopId=</c> (<c>lead.read</c> at the store): exactly the people <c>assignLead</c> accepts there
/// (<see cref="LeadRouter.EligibleUsersAsync"/>: active, holding <c>lead.write</c> at the store, from the tables), by name in
/// <see cref="PeopleDirectory.NamesOrder"/>. One directory read; while the key that protects names cannot be reached every name is
/// "Name unavailable" and the list still answers. No paging.</item>
/// <item><c>GET /api/crm/lead-sources</c> (<c>lead.read</c> at any store; sources belong to the whole dealership): live sources by name then
/// id, at most <see cref="MaxLeadSources"/> (as the staff list).</item>
/// <item><c>GET /api/crm/sending-templates?rooftopId=&amp;channel=</c> (<c>lead.write</c> at the store, as sending): the live templates of the
/// channel (<c>Sms</c> or <c>Email</c>) that the send path accepts at the store (dealership-wide or that store's; <c>MessageService.QueueAsync</c>),
/// by name then id, at most <see cref="MaxTemplates"/>. Changing templates stays with <c>crm.configure</c> (<see cref="TemplateEndpoints"/>).</item>
/// </list>
/// </summary>
public static class CrmLookupEndpoints
{
    public const int MaxLeadSources = 500;
    public const int MaxTemplates = 200;

    public static IEndpointRouteBuilder MapCrmLookupEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/crm/assignable-people", AssignablePeopleAsync).RequirePermission("lead.read")
            .Documented().WithName("listAssignablePeople").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<AssignablePerson>>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your lead.read rooftops (problem type not-found).");
        app.MapGet("/api/crm/lead-sources", LeadSourcesAsync).RequirePermission("lead.read")
            .Documented().WithName("listLeadSources").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<LeadSourceOption>>();
        app.MapGet("/api/crm/sending-templates", SendingTemplatesAsync).RequirePermission("lead.write")
            .Documented().WithName("listSendingTemplates").WithTags(OpenApiSetup.CrmTag).Produces<IReadOnlyList<SendingTemplate>>()
            .WithProblem(StatusCodes.Status404NotFound, "The rooftop is outside your lead.write rooftops (problem type not-found).");
        return app;
    }

    private static async Task<IResult> AssignablePeopleAsync(
        string? rooftopId, PlatformDbContext db, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var rooftop = Rooftop(rooftopId, errors);
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        if (!scope.AllowedRooftops("lead.read").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");

        var ids = await LeadRouter.EligibleUsersAsync(db, rooftop, ct);
        var names = await people.NamesAsync(db, ids, ct);
        var rows = ids.Select(id => new PersonName(id, names.GetValueOrDefault(id) ?? PeopleDirectory.UnavailableName, true))
            .Order(PeopleDirectory.NamesOrder);
        return TypedResults.Ok<IReadOnlyList<AssignablePerson>>([.. rows.Select(p => new AssignablePerson(p.Id, p.DisplayName))]);
    }

    private static async Task<IResult> LeadSourcesAsync(PlatformDbContext db, CancellationToken ct)
    {
        // The soft-delete query filter leaves deleted sources out; RLS keeps other dealerships' rows out.
        var rows = await db.Set<LeadSource>().AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id).Take(MaxLeadSources)
            .Select(s => new { s.Id, s.Name, s.Category }).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<LeadSourceOption>>([.. rows.Select(s => new LeadSourceOption(s.Id, s.Name, s.Category.ToString()))]);
    }

    private static async Task<IResult> SendingTemplatesAsync(
        string? rooftopId, string? channel, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var rooftop = Rooftop(rooftopId, errors);
        var only = PipelineHttp.ParseEnum<ContactChannel>(channel);
        if (only is not (ContactChannel.Sms or ContactChannel.Email))
            errors["channel"] = "Must be Sms or Email.";
        if (errors.Count > 0)
            return PipelineHttp.Invalid(errors);
        if (!scope.AllowedRooftops("lead.write").Contains(rooftop))
            return PipelineHttp.NotFound("The rooftop was not found.");

        // Exactly what the send path accepts (MessageService.QueueAsync): live (query filter), the same channel, dealership-wide or this store's.
        var c = only!.Value;
        var rows = await db.Set<MessageTemplate>().AsNoTracking()
            .Where(t => t.Channel == c && (t.RooftopId == null || t.RooftopId == rooftop))
            .OrderBy(t => t.Name).ThenBy(t => t.Id).Take(MaxTemplates)
            .Select(t => new { t.Id, t.Name, t.Channel, t.Subject, t.Body }).ToListAsync(ct);
        return TypedResults.Ok<IReadOnlyList<SendingTemplate>>([.. rows.Select(t => new SendingTemplate(t.Id, t.Name, t.Channel.ToString(), t.Subject, t.Body))]);
    }

    internal static Guid Rooftop(string? value, Dictionary<string, string> errors)
    {
        if (Guid.TryParse(value, out var rooftop))
            return rooftop;
        errors["rooftopId"] = "Required: a rooftop id.";
        return Guid.Empty;
    }
}
