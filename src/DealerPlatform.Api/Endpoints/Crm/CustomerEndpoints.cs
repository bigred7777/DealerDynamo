using System.Text.Json;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Hosting;
using DealerPlatform.Crm.Contacts;
using DealerPlatform.Crm.Intake;
using DealerPlatform.Crm.Messaging;
using DealerPlatform.Crm.Reporting;
using DealerPlatform.Crm.Showroom;
using DealerPlatform.Data;
using DealerPlatform.Data.Auditing;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Interceptors;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Api.Endpoints.Crm;

/// <summary>
/// <c>/api/customers</c>: create, search, the customer 360, merge-patch (If-Match), contact points (soft delete) and append-only
/// consent. Customers are tenant-wide (any rooftop's <c>customer.read</c> sees them); the 360's rooftop-owned sections are limited to
/// the rooftops where the user holds that section's permission: leads, opportunities and their activities <c>lead.read</c>, deals
/// <c>deal.read</c>, repair orders <c>ro.read</c>. A primary rooftop outside the user's <c>customer.write</c> rooftops is 404.
/// Request and response bodies never reach the logs (PII). The 360's lead and opportunity rows name their salesperson (CRM daily work Task 3):
/// one <see cref="ICrmPeopleNames"/> read for both, "Name unavailable" while the key that protects names cannot be reached.
/// <para>
/// Sensitive data (<c>/api/customers/{id}/sensitive</c>, <see cref="SensitiveDataService"/>): PUT (<c>customer.write</c>) merges into
/// the record (absent keeps, null clears) and answers 204 without echoing anything; GET (<c>customer.sensitive.read</c>) decrypts
/// through the audited <c>SensitiveFieldReader</c> and always writes a <c>Read:Record</c> audit row. The 360 shows only <c>ssnLast4</c> (and the sensitive row's version, so a writer who may not read
/// the values can still send If-Match).
/// </para>
/// </summary>
public static class CustomerEndpoints
{
    public const int ActivityLimit = 50;
    private const int DefaultPageSize = 25;
    private const int MaxPageSize = 100;

    public sealed record EmailRequest(string? Address, string? Label, bool IsPrimary);

    public sealed record PhoneRequest(string? Number, string? Label, bool IsPrimary);

    public sealed record CreateCustomerRequest(
        string? Type, string? FirstName, string? LastName, string? CompanyName, List<EmailRequest>? Emails, List<PhoneRequest>? Phones,
        Guid? PrimaryRooftopId);

    /// <summary>Staff-recorded consent. The basis (always Verbal) and the source (staff:{userId}) are server-side; any sent are ignored.</summary>
    public sealed record ConsentRequest(string? Channel, string? ContactPoint, string? Status, string? EvidenceRef);

    public sealed record CreatedResponse(Guid Id);

    /// <summary>The decrypted sensitive record. Dates are ISO <c>yyyy-MM-dd</c>; <c>ssn</c> is 9 digits without dashes.</summary>
    public sealed record SensitiveView(
        string? Ssn, string? SsnLast4, DateOnly? DateOfBirth, string? DriverLicenseNumber, string? DriverLicenseState, DateOnly? DriverLicenseExpiry);

    public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int Total);

    public sealed record CustomerListItem(
        Guid Id, string Type, string? FirstName, string? LastName, string? CompanyName, string? PrimaryEmail, string? PrimaryPhone,
        Guid? PrimaryRooftopId, bool PossibleDuplicate);

    public sealed record ConsentView(string Channel, string Status, DateTime CapturedAt, string Source, string Basis);

    /// <summary>
    /// A customer email. <c>UndeliverableAt</c> / <c>UndeliverableReason</c> (user decision 5): set when the provider reported a hard bounce
    /// (reason <c>hard-bounce</c>); null while deliverable. Email to a flagged address is refused (<c>email-undeliverable</c>).
    /// </summary>
    public sealed record EmailView(
        Guid Id, string Address, string Label, bool IsPrimary, IReadOnlyList<ConsentView> Consents, DateTime? UndeliverableAt, string? UndeliverableReason);

    public sealed record PhoneView(Guid Id, string Number, string Label, bool IsPrimary, IReadOnlyList<ConsentView> Consents);

    public sealed record LeadView(
        Guid Id, Guid RooftopId, string Type, string Status, DateTime ReceivedAt, Guid? AssignedUserId, Guid? DuplicateOfLeadId, string? AssignedUserDisplayName);

    public sealed record OpportunityView(
        Guid Id, Guid RooftopId, Guid? LeadId, string Stage, Guid? SalespersonId, DateOnly? ExpectedCloseDate, Guid? DealId, string? SalespersonDisplayName);

    public sealed record ActivityView(Guid Id, string Kind, string? Direction, string? Outcome, string? Body, Guid? LeadId, Guid? OpportunityId, Guid? UserId, DateTime OccurredAt);

    public sealed record Customer360(
        Guid Id, string Type, string? FirstName, string? LastName, string? CompanyName, string? PreferredContactMethod,
        string? PreferredLanguage, Guid? PrimaryRooftopId, Guid? OwnerUserId, string LifecycleStage, string? Source, bool PossibleDuplicate,
        DateTime CreatedAt, string RowVersion, string? SsnLast4, string? SensitiveRowVersion,
        IReadOnlyList<EmailView> Emails, IReadOnlyList<PhoneView> Phones, IReadOnlyList<CustomerVehicleView> Vehicles,
        IReadOnlyList<LeadView> Leads, IReadOnlyList<OpportunityView> Opportunities, IReadOnlyList<CustomerDealView> Deals,
        IReadOnlyList<CustomerRepairOrderView> RepairOrders, IReadOnlyList<ActivityView> Activities);

    public static IEndpointRouteBuilder MapCustomerEndpoints(this IEndpointRouteBuilder app)
    {
        var customers = app.MapGroup("/api/customers");
        // CRM daily work Task 1: the operations the screens use are documented one by one (sensitive data is not).
        customers.MapPost("", CreateAsync).RequirePermission("customer.write")
            .Documented().WithName("createCustomer").WithTags(OpenApiSetup.CrmTag).Produces<CreatedResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status404NotFound, "The primaryRooftopId is outside your customer.write rooftops (problem type not-found).")
            .WithProblem(StatusCodes.Status409Conflict, "The customer conflicts with a concurrent change (problem type conflict).");
        customers.MapGet("", SearchAsync).RequirePermission("customer.read")
            .Documented().WithName("searchCustomers").WithTags(OpenApiSetup.CrmTag).Produces<PagedResult<CustomerListItem>>();
        customers.MapGet("/{id:guid}", GetAsync).RequirePermission("customer.read")
            .Documented().WithName("getCustomer").WithTags(OpenApiSetup.CrmTag).Produces<Customer360>().WithETag(StatusCodes.Status200OK);
        // The body is a JSON merge patch read as raw JSON (absent and null differ): documented as an open object.
        customers.MapPatch("/{id:guid}", PatchAsync).RequirePermission("customer.write")
            .Documented().WithName("updateCustomer").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithIfMatch(IfMatchUse.Required).WithETag(StatusCodes.Status204NoContent);
        customers.MapPost("/{id:guid}/emails", AddEmailAsync).RequirePermission("customer.write")
            .Documented().WithName("addCustomerEmail").WithTags(OpenApiSetup.CrmTag).Produces<CreatedResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status409Conflict, "The customer already has this email address, or it was changed at the same time (problem type conflict).");
        customers.MapPost("/{id:guid}/phones", AddPhoneAsync).RequirePermission("customer.write")
            .Documented().WithName("addCustomerPhone").WithTags(OpenApiSetup.CrmTag).Produces<CreatedResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status409Conflict, "The customer already has this phone number, or it was changed at the same time (problem type conflict).");
        customers.MapDelete("/{id:guid}/emails/{pointId:guid}", DeleteEmailAsync).RequirePermission("customer.write")
            .Documented().WithName("removeCustomerEmail").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The email address was changed at the same time (problem type conflict).");
        customers.MapDelete("/{id:guid}/phones/{pointId:guid}", DeletePhoneAsync).RequirePermission("customer.write")
            .Documented().WithName("removeCustomerPhone").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The phone number was changed at the same time (problem type conflict).");
        customers.MapDelete("/{id:guid}/emails/{pointId:guid}/undeliverable", ClearUndeliverableAsync).RequirePermission("customer.write")
            .Documented().WithName("clearEmailUndeliverable").WithTags(OpenApiSetup.CrmTag).Produces(StatusCodes.Status204NoContent)
            .WithProblem(StatusCodes.Status409Conflict, "The email address was changed at the same time (problem type conflict).");
        // Consent is append-only: no update or delete route (and no UPDATE/DELETE grant for dp_app).
        customers.MapPost("/{id:guid}/consents", AddConsentAsync).RequirePermission("customer.write")
            .Documented().WithName("recordConsent").WithTags(OpenApiSetup.CrmTag).Produces<CreatedResponse>(StatusCodes.Status201Created)
            .WithProblem(StatusCodes.Status409Conflict, "An OptIn on a contact point the customer opted out of: only the customer can opt back in (problem type opted-out).");
        customers.MapPut("/{id:guid}/sensitive", PutSensitiveAsync).RequirePermission("customer.write");
        customers.MapGet("/{id:guid}/sensitive", GetSensitiveAsync).RequirePermission("customer.sensitive.read");
        return app;
    }

    private static async Task<IResult> CreateAsync(
        CreateCustomerRequest body, PlatformDbContext db, CustomerService customers, IRooftopScope scope, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var type = ParseEnum<CustomerType>(body.Type);
        if (type is null)
            errors["type"] = "Must be Individual or Business.";
        var emails = (body.Emails ?? []).Select((e, i) => new NewEmail(e?.Address ?? "", Label(e?.Label, ContactLabel.Other, $"emails[{i}].label", errors), e?.IsPrimary ?? false)).ToList();
        var phones = (body.Phones ?? []).Select((p, i) => new NewPhone(p?.Number ?? "", Label(p?.Label, ContactLabel.Mobile, $"phones[{i}].label", errors), p?.IsPrimary ?? false)).ToList();
        var input = new NewCustomer(type ?? CustomerType.Individual, body.FirstName, body.LastName, body.CompanyName, body.PrimaryRooftopId, emails, phones);
        foreach (var (field, message) in CustomerService.Validate(input))
            if (!(field == "lastName" && type is null))
                errors.TryAdd(field, message);
        if (errors.Count > 0)
            return Invalid(errors);

        if (body.PrimaryRooftopId is { } rooftop && !scope.AllowedRooftops("customer.write").Contains(rooftop))
            return RooftopNotFound();

        var customer = customers.Create(db, input);
        if (!await SaveOrConflictAsync(db, ct))
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The customer conflicts with a concurrent change.");
        return TypedResults.Created($"/api/customers/{customer.Id}", new CreatedResponse(customer.Id));
    }

    private static async Task<IResult> SearchAsync(string? q, int? page, int? pageSize, PlatformDbContext db, CancellationToken ct)
    {
        var p = page ?? 1;
        var size = pageSize ?? DefaultPageSize;
        if (p < 1)
            return Invalid(new() { ["page"] = "Must be 1 or more." });
        if (size is < 1 or > MaxPageSize)
            return Invalid(new() { ["pageSize"] = $"Must be between 1 and {MaxPageSize}." });

        var query = db.Set<Customer>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            // An exact normalised email, an exact normalised phone, or a last-name / company prefix (2+ characters). LIKE
            // wildcards in q are literal (EF escapes StartsWith).
            var email = q.Contains('@', StringComparison.Ordinal) ? ContactPoints.NormalizeEmail(q) : null;
            var phone = ContactPoints.NormalizePhone(q);
            var prefix = q.Trim();
            if (prefix.Length < 2)
                prefix = null;
            if (email is null && phone is null && prefix is null)
                return Invalid(new() { ["q"] = "Search for an email, a phone number, or at least 2 characters of a last or company name." });

            var emails = db.Set<CustomerEmail>();
            var phones = db.Set<CustomerPhone>();
            query = query.Where(c =>
                (email != null && emails.Any(e => e.CustomerId == c.Id && e.Address == email))
                || (phone != null && phones.Any(x => x.CustomerId == c.Id && x.Number == phone))
                || (prefix != null && ((c.LastName != null && c.LastName.StartsWith(prefix)) || (c.CompanyName != null && c.CompanyName.StartsWith(prefix)))));
        }

        var total = await query.CountAsync(ct);
        var items = await query
            .OrderBy(c => c.LastName ?? c.CompanyName).ThenBy(c => c.FirstName).ThenBy(c => c.Id)
            .Skip((p - 1) * size).Take(size)
            .Select(c => new
            {
                c.Id, c.Type, c.FirstName, c.LastName, c.CompanyName, c.PrimaryRooftopId, c.PossibleDuplicate,
                Email = db.Set<CustomerEmail>().Where(e => e.CustomerId == c.Id && e.IsPrimary).Select(e => e.Address).FirstOrDefault(),
                Phone = db.Set<CustomerPhone>().Where(x => x.CustomerId == c.Id && x.IsPrimary).Select(x => x.Number).FirstOrDefault(),
            })
            .ToListAsync(ct);
        return TypedResults.Ok(new PagedResult<CustomerListItem>(
            [.. items.Select(c => new CustomerListItem(c.Id, c.Type.ToString(), c.FirstName, c.LastName, c.CompanyName, c.Email, c.Phone, c.PrimaryRooftopId, c.PossibleDuplicate))],
            p, size, total));
    }

    /// <summary>
    /// The 360. Sequential queries on the request's context (a DbContext runs one query at a time): profile, contact points, their
    /// latest consents, vehicles, leads, opportunities, deals, repair orders and the last <see cref="ActivityLimit"/> activities.
    /// </summary>
    private static async Task<IResult> GetAsync(
        Guid id, HttpResponse response, PlatformDbContext db, CrmReadQueries reads, IRooftopScope scope, ICrmPeopleNames people, CancellationToken ct)
    {
        var customer = await db.Set<Customer>().AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null)
            return CustomerNotFound();

        var emails = await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.CustomerId == id)
            .OrderByDescending(e => e.IsPrimary).ThenBy(e => e.Address).ToListAsync(ct);
        var phones = await db.Set<CustomerPhone>().AsNoTracking().Where(x => x.CustomerId == id)
            .OrderByDescending(x => x.IsPrimary).ThenBy(x => x.Number).ToListAsync(ct);

        // Consent belongs to the contact point, not the customer: the latest row per (channel, point), whoever recorded it.
        var points = emails.Select(e => e.Address).Concat(phones.Select(x => x.Number)).Distinct().ToList();
        var consents = points.Count == 0
            ? []
            : await ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().AsNoTracking())
                .Where(c => points.Contains(c.ContactPoint))
                .ToListAsync(ct);
        IReadOnlyList<ConsentView> ConsentsFor(string point, params ContactChannel[] channels) =>
        [
            .. channels.Select(ch => consents.Where(c => c.ContactPoint == point && c.Channel == ch).OrderByDescending(c => c.CapturedAt).ThenByDescending(c => c.CreatedAt).FirstOrDefault())
                .OfType<ContactConsent>()
                .Select(c => new ConsentView(c.Channel.ToString(), c.Status.ToString(), c.CapturedAt, c.Source, c.Basis.ToString())),
        ];

        var leadRooftops = scope.AllowedRooftops("lead.read").ToList();
        var leads = await db.Set<Lead>().AsNoTracking()
            .Where(l => l.CustomerId == id && leadRooftops.Contains(l.RooftopId))
            .OrderByDescending(l => l.ReceivedAt).ThenBy(l => l.Id)
            .Select(l => new { l.Id, l.RooftopId, l.Type, l.Status, l.ReceivedAt, l.AssignedUserId, l.DuplicateOfLeadId })
            .ToListAsync(ct);
        var opportunities = await db.Set<Opportunity>().AsNoTracking()
            .Where(o => o.CustomerId == id && leadRooftops.Contains(o.RooftopId))
            .OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Select(o => new { o.Id, o.RooftopId, o.LeadId, o.Stage, o.SalespersonId, o.ExpectedCloseDate, o.DealId })
            .ToListAsync(ct);

        // Activities on the customer or on its leads/opportunities; one tied to a lead or opportunity at a rooftop outside the
        // user's lead.read scope is hidden like the lead itself.
        var allLeads = db.Set<Lead>();
        var allOpportunities = db.Set<Opportunity>();
        var activities = await db.Set<Activity>().AsNoTracking()
            .Where(a => a.CustomerId == id
                        || allLeads.Any(l => l.Id == a.LeadId && l.CustomerId == id)
                        || allOpportunities.Any(o => o.Id == a.OpportunityId && o.CustomerId == id))
            .Where(a => (a.LeadId == null || allLeads.Any(l => l.Id == a.LeadId && leadRooftops.Contains(l.RooftopId)))
                        && (a.OpportunityId == null || allOpportunities.Any(o => o.Id == a.OpportunityId && leadRooftops.Contains(o.RooftopId))))
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id)
            .Take(ActivityLimit)
            .ToListAsync(ct);
        // The people the lead and opportunity rows and the showroom notes name (only rows at the caller's lead.read stores), in one read (CRM
        // daily work Task 3).
        var names = await people.NamesAsync(db,
        [
            .. leads.Select(l => l.AssignedUserId).Concat(opportunities.Select(o => o.SalespersonId)).OfType<Guid>(),
            .. activities.SelectMany(a => VisitNotes.PeopleIn(a.UserId, a.Outcome, a.Body)),
        ], ct);

        // Last four only: the encrypted columns are never selected here.
        var sensitive = await db.Set<CustomerSensitive>().AsNoTracking().Where(s => s.CustomerId == id)
            .Select(s => new { s.SsnLast4, s.RowVersion }).SingleOrDefaultAsync(ct);

        var vehicles = await reads.VehiclesFor(id, ct);
        var deals = await reads.DealsFor(id, scope.AllowedRooftops("deal.read"), ct);
        var repairOrders = await reads.RepairOrdersFor(id, scope.AllowedRooftops("ro.read"), ct);

        // The answer carries the last four of the SSN and every phone and address: never stored by the browser (as the sensitive read).
        response.Headers.CacheControl = "no-store";
        IfMatch.SetETag(response, customer.RowVersion);
        return TypedResults.Ok(new Customer360(
            customer.Id, customer.Type.ToString(), customer.FirstName, customer.LastName, customer.CompanyName,
            customer.PreferredContactMethod?.ToString(), customer.PreferredLanguage, customer.PrimaryRooftopId, customer.OwnerUserId,
            customer.LifecycleStage.ToString(), customer.Source, customer.PossibleDuplicate, customer.CreatedAt,
            Convert.ToBase64String(customer.RowVersion), sensitive?.SsnLast4,
            sensitive is null ? null : Convert.ToBase64String(sensitive.RowVersion),
            [.. emails.Select(e => new EmailView(e.Id, e.Address, e.Label.ToString(), e.IsPrimary, ConsentsFor(e.Address, ContactChannel.Email),
                e.UndeliverableAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null, e.UndeliverableReason))],
            [.. phones.Select(x => new PhoneView(x.Id, x.Number, x.Label.ToString(), x.IsPrimary, ConsentsFor(x.Number, ContactChannel.Sms, ContactChannel.Call)))],
            vehicles,
            [.. leads.Select(l => new LeadView(l.Id, l.RooftopId, l.Type.ToString(), l.Status.ToString(), l.ReceivedAt, l.AssignedUserId, l.DuplicateOfLeadId,
                LeadEndpoints.NameOf(names, l.AssignedUserId)))],
            [.. opportunities.Select(o => new OpportunityView(o.Id, o.RooftopId, o.LeadId, o.Stage.ToString(), o.SalespersonId, o.ExpectedCloseDate, o.DealId,
                LeadEndpoints.NameOf(names, o.SalespersonId)))],
            deals, repairOrders,
            [.. activities.Select(a => new ActivityView(a.Id, a.Kind.ToString(), a.Direction?.ToString(), a.Outcome,
                VisitNotes.Read(a.UserId, a.Outcome, a.Body, names), a.LeadId, a.OpportunityId, a.UserId, a.OccurredAt))]));
    }

    /// <summary>
    /// JSON merge-patch of the profile (RFC 7396): a property present sets the field, an explicit null clears an optional one, an
    /// absent one is left alone. Unknown properties are refused (400), so a typo never silently does nothing.
    /// </summary>
    private static async Task<IResult> PatchAsync(
        Guid id, JsonElement body, HttpRequest request, HttpResponse response, PlatformDbContext db, IRooftopScope scope, CancellationToken ct)
    {
        if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
            return precondition!;
        var customer = await db.Set<Customer>().SingleOrDefaultAsync(c => c.Id == id, ct);
        if (customer is null)
            return CustomerNotFound();
        if (!customer.RowVersion.AsSpan().SequenceEqual(rowVersion))
            return IfMatch.Stale();
        if (body.ValueKind != JsonValueKind.Object)
            return Invalid(new() { [""] = "The body must be a JSON object." });

        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        Guid? newRooftop = null;
        var rooftopChanged = false;
        foreach (var property in body.EnumerateObject())
        {
            var value = property.Value;
            var isNull = value.ValueKind == JsonValueKind.Null;
            string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            switch (property.Name)
            {
                case "type":
                    if (ParseEnum<CustomerType>(text) is { } type) customer.Type = type;
                    else errors["type"] = "Must be Individual or Business.";
                    break;
                case "firstName":
                case "lastName":
                case "companyName":
                case "preferredLanguage":
                    if (!isNull && text is null)
                    {
                        errors[property.Name] = "Must be a string or null.";
                        break;
                    }

                    var clean = string.IsNullOrWhiteSpace(text) ? null : text.Trim();
                    var max = property.Name switch { "companyName" => 200, "preferredLanguage" => 16, _ => 100 };
                    if (clean?.Length > max)
                        errors[property.Name] = $"At most {max} characters.";
                    else if (property.Name == "firstName") customer.FirstName = clean;
                    else if (property.Name == "lastName") customer.LastName = clean;
                    else if (property.Name == "companyName") customer.CompanyName = clean;
                    else customer.PreferredLanguage = clean;
                    break;
                case "preferredContactMethod":
                    if (isNull) customer.PreferredContactMethod = null;
                    else if (ParseEnum<ContactChannel>(text) is { } channel) customer.PreferredContactMethod = channel;
                    else errors["preferredContactMethod"] = "Must be Call, Sms, Email or null.";
                    break;
                case "lifecycleStage":
                    if (ParseEnum<LifecycleStage>(text) is { } stage) customer.LifecycleStage = stage;
                    else errors["lifecycleStage"] = "Must be Prospect, Customer or Lost.";
                    break;
                case "possibleDuplicate":
                    if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) customer.PossibleDuplicate = value.GetBoolean();
                    else errors["possibleDuplicate"] = "Must be true or false.";
                    break;
                case "primaryRooftopId":
                    rooftopChanged = true;
                    if (isNull) newRooftop = null;
                    else if (Guid.TryParse(text, out var rooftop)) newRooftop = rooftop;
                    else errors["primaryRooftopId"] = "Must be a rooftop id or null.";
                    break;
                default:
                    errors[property.Name] = "Unknown or read-only property.";
                    break;
            }
        }

        if (customer.Type == CustomerType.Business && customer.CompanyName is null)
            errors.TryAdd("companyName", "A business customer needs a company name.");
        if (customer.Type == CustomerType.Individual && customer.FirstName is null && customer.LastName is null)
            errors.TryAdd("lastName", "An individual customer needs a first or last name.");
        if (errors.Count > 0)
            return Invalid(errors);

        if (rooftopChanged)
        {
            if (newRooftop is { } r && !scope.AllowedRooftops("customer.write").Contains(r))
                return RooftopNotFound();
            customer.PrimaryRooftopId = newRooftop;
        }

        // The database re-checks the version: a write between our read and this save fails here, not silently.
        db.Entry(customer).Property(c => c.RowVersion).OriginalValue = rowVersion;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return IfMatch.Stale();
        }

        IfMatch.SetETag(response, customer.RowVersion);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> AddEmailAsync(Guid id, EmailRequest body, PlatformDbContext db, CustomerService customers, CancellationToken ct)
    {
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return CustomerNotFound();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var label = Label(body.Label, ContactLabel.Other, "label", errors);
        if (ContactPoints.NormalizeEmail(body.Address ?? "") is null)
            errors["address"] = "Not a valid email address.";
        if (errors.Count > 0)
            return Invalid(errors);

        // One transaction: AddEmailAsync demotes the old primary immediately; a failed insert must undo that.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var added = await customers.AddEmailAsync(db, id, new NewEmail(body.Address!, label, body.IsPrimary), ct);
        if (added.Duplicate || !await SaveOrConflictAsync(db, ct))
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The customer already has this email address, or it was changed at the same time.");
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/api/customers/{id}/emails/{added.Id}", new CreatedResponse(added.Id!.Value));
    }

    private static async Task<IResult> AddPhoneAsync(Guid id, PhoneRequest body, PlatformDbContext db, CustomerService customers, CancellationToken ct)
    {
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return CustomerNotFound();
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var label = Label(body.Label, ContactLabel.Mobile, "label", errors);
        if (ContactPoints.NormalizePhone(body.Number ?? "") is null)
            errors["number"] = "Not a valid phone number.";
        if (errors.Count > 0)
            return Invalid(errors);

        // One transaction: AddPhoneAsync demotes the old primary immediately; a failed insert must undo that.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var added = await customers.AddPhoneAsync(db, id, new NewPhone(body.Number!, label, body.IsPrimary), ct);
        if (added.Duplicate || !await SaveOrConflictAsync(db, ct))
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The customer already has this phone number, or it was changed at the same time.");
        await tx.CommitAsync(ct);
        return TypedResults.Created($"/api/customers/{id}/phones/{added.Id}", new CreatedResponse(added.Id!.Value));
    }

    private static async Task<IResult> DeleteEmailAsync(Guid id, Guid pointId, PlatformDbContext db, CancellationToken ct)
    {
        var emails = await db.Set<CustomerEmail>().Where(e => e.CustomerId == id).ToListAsync(ct);
        var email = emails.SingleOrDefault(e => e.Id == pointId);
        if (email is null || !await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The email address was not found.");
        // Two saves in one transaction: the soft delete first, then the promotion, or the one-primary index could see two.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Remove(email); // soft delete (ISoftDeletable)
        if (!await SaveOrConflictAsync(db, ct))
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The email address was changed at the same time.");
        if (email.IsPrimary && emails.Where(e => e.Id != pointId).OrderBy(e => e.Address, StringComparer.Ordinal).FirstOrDefault() is { } next)
        {
            next.IsPrimary = true;
            if (!await SaveOrConflictAsync(db, ct))
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The email address was changed at the same time.");
        }

        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// User decision 5: staff clear an email's undeliverable flag (after confirming the address works, e.g. the mailbox was fixed). Same
    /// permission as editing the customer (<c>customer.write</c>). 404 when the customer or this email of theirs does not exist (or is
    /// deleted).
    /// <list type="bullet">
    /// <item><b>Per address</b> (review fix round 1, M5): every live email point of the tenant with this normalised address is cleared, the
    /// scope a hard bounce flags. One audit row per point cleared (<see cref="UndeliverableEmails.ClearedAuditAction"/>: the customer id, the
    /// requested point id and the previous reason code, never the address).</item>
    /// <item><b>SendGrid</b> (review fix round 1, I2): one outbox event <c>crm.email.bounce_clear</c> (the point id only) in the same transaction;
    /// its consumer lifts only the bounce suppression, never unsubscribes or spam reports.</item>
    /// <item><b>Concurrency</b> (M3): like the existing contact-point DELETE routes there is no If-Match (an email has no ETag of its own, and
    /// clearing changes no customer field); a RowVersion conflict with a concurrent change of a point answers 409. Idempotent: when no point is
    /// flagged, 204 with nothing written and no event.</item>
    /// </list>
    /// </summary>
    private static async Task<IResult> ClearUndeliverableAsync(Guid id, Guid pointId, PlatformDbContext db, CancellationToken ct)
    {
        var email = await db.Set<CustomerEmail>().AsNoTracking().SingleOrDefaultAsync(e => e.Id == pointId && e.CustomerId == id, ct);
        if (email is null || !await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The email address was not found.");
        var flagged = await db.Set<CustomerEmail>().Where(e => e.Address == email.Address && e.UndeliverableAt != null).ToListAsync(ct);
        if (flagged.Count == 0)
            return TypedResults.NoContent();

        // One transaction: the audit rows (inserted directly), the cleared points and the outbox event commit together or not at all.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var point in flagged)
        {
            await db.AuditActionAsync(nameof(CustomerEmail), point.Id, UndeliverableEmails.ClearedAuditAction,
                JsonSerializer.Serialize(new { customerId = point.CustomerId, requestedEmailId = pointId, previousReason = point.UndeliverableReason }, AuditSettings.Json), ct);
            point.UndeliverableAt = null;
            point.UndeliverableReason = null;
        }

        db.Outbox.Enqueue(DealerPlatform.Crm.Contracts.CrmEvents.EmailBounceClear, new DealerPlatform.Crm.Contracts.EmailBounceClearEvent(pointId));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The email address was changed at the same time.");
        }

        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> DeletePhoneAsync(Guid id, Guid pointId, PlatformDbContext db, CancellationToken ct)
    {
        var phones = await db.Set<CustomerPhone>().Where(x => x.CustomerId == id).ToListAsync(ct);
        var phone = phones.SingleOrDefault(x => x.Id == pointId);
        if (phone is null || !await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The phone number was not found.");
        // Two saves in one transaction: the soft delete first, then the promotion, or the one-primary index could see two.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.Remove(phone); // soft delete (ISoftDeletable)
        if (!await SaveOrConflictAsync(db, ct))
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The phone number was changed at the same time.");
        if (phone.IsPrimary && phones.Where(x => x.Id != pointId).OrderBy(x => x.Number, StringComparer.Ordinal).FirstOrDefault() is { } next)
        {
            next.IsPrimary = true;
            if (!await SaveOrConflictAsync(db, ct))
                return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.Conflict, "The phone number was changed at the same time.");
        }

        await tx.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// Staff-recorded consent (Verbal, <c>staff:{userId}</c>). An <c>OptOut</c> for SMS or email takes the same path as the "customer asked
    /// to stop" button (<see cref="RevocationService.StaffOptOutAsync"/>, final review M3): point lock, the point's Open possible
    /// revocation confirmed, automated cadence steps stopped. An <c>OptIn</c> on a point whose latest row is an opt-out is 409
    /// <c>opted-out</c> (U2, final review I2): only the customer's own START or a written form can opt back in.
    /// </summary>
    private static async Task<IResult> AddConsentAsync(
        Guid id, ConsentRequest body, PlatformDbContext db, CustomerService customers, RevocationService revocations, CancellationToken ct)
    {
        if (!await db.Set<Customer>().AnyAsync(c => c.Id == id, ct))
            return CustomerNotFound();
        var channel = ParseEnum<ContactChannel>(body.Channel);
        var status = ParseEnum<ConsentStatus>(body.Status);
        if (status == ConsentStatus.OptOut && channel is ContactChannel.Sms or ContactChannel.Email)
        {
            var optOut = await revocations.StaffOptOutAsync(db, id, channel, body.ContactPoint, ct, body.EvidenceRef);
            return optOut.Outcome switch
            {
                RevocationOutcome.Ok => TypedResults.Created($"/api/customers/{id}/consents/{optOut.ConsentId}", new CreatedResponse(optOut.ConsentId!.Value)),
                RevocationOutcome.NotFound => CustomerNotFound(),
                _ => Invalid(new Dictionary<string, string>(optOut.Errors ?? new Dictionary<string, string>())),
            };
        }

        var recorded = await LeadTransaction.RunAsync(db, token => customers.RecordConsentAsync(db, id,
            channel ?? (ContactChannel)(-1), body.ContactPoint ?? "", status ?? (ConsentStatus)(-1), ConsentBasis.Verbal,
            RevocationService.StaffSource(db.Tenant.UserId), body.EvidenceRef, ConsentCapturedBy.Dealer, token), ct);
        if (recorded.Errors.Count > 0)
            return Invalid(new Dictionary<string, string>(recorded.Errors));
        if (recorded.Refused == CustomerService.OptedOutRefusal)
            return Problems.Result(StatusCodes.Status409Conflict, ProblemTypes.OptedOut, "The contact point is opted out.",
                "The customer opted out of this channel. Only the customer can opt back in (for SMS by texting START), or a signed written consent.");
        return TypedResults.Created($"/api/customers/{id}/consents/{recorded.Id}", new CreatedResponse(recorded.Id!.Value));
    }

    /// <summary>
    /// Merges into the customer's sensitive record (ruling R17): a property left out keeps the stored value, an explicit null (or a
    /// blank string) clears it, a value replaces it. So a writer who may not read the values can never erase what it cannot see.
    /// Unknown properties are refused (400). If-Match: with no record yet none is needed (one sent
    /// is 412: it cannot match); once a record exists its ETag (from this PUT's response, GET .../sensitive or the 360's
    /// <c>sensitiveRowVersion</c>) is required, 428 without, 412 when stale. 204 with the new ETag; no value is ever echoed, and
    /// validation problems name fields, never values.
    /// </summary>
    private static async Task<IResult> PutSensitiveAsync(
        Guid id, JsonElement body, HttpRequest request, HttpResponse response, PlatformDbContext db, SensitiveDataService sensitive, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object)
            return Invalid(new() { [""] = "The body must be a JSON object." });
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var raw = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var property in body.EnumerateObject())
        {
            if (!SensitiveFields.All.Contains(property.Name))
                errors[property.Name] = "Unknown property.";
            else if (property.Value.ValueKind == JsonValueKind.String)
                raw[property.Name] = property.Value.GetString();
            else if (property.Value.ValueKind == JsonValueKind.Null)
                raw[property.Name] = null;
            else
                errors[property.Name] = "Must be a string or null.";
        }

        var validation = SensitiveDataService.Validate(new SensitiveDataInput(
            raw.GetValueOrDefault("ssn"), raw.GetValueOrDefault("dateOfBirth"), raw.GetValueOrDefault("driverLicenseNumber"),
            raw.GetValueOrDefault("driverLicenseState"), raw.GetValueOrDefault("driverLicenseExpiry")), sensitive.Today);
        foreach (var (field, message) in validation.Errors)
            errors.TryAdd(field, message);
        if (errors.Count > 0)
            return Invalid(errors);

        byte[]? ifMatch = null;
        if (request.Headers.IfMatch.Count > 0)
        {
            if (!IfMatch.TryRead(request, out var rowVersion, out var precondition))
                return precondition!;
            ifMatch = rowVersion;
        }

        var saved = await sensitive.SaveAsync(db, id, new SensitiveChanges(validation.Values!, raw.Keys.ToHashSet(StringComparer.Ordinal)), ifMatch, ct);
        switch (saved.Status)
        {
            case SensitiveSaveStatus.CustomerNotFound:
                return CustomerNotFound();
            case SensitiveSaveStatus.PreconditionRequired:
                return Problems.Result(StatusCodes.Status428PreconditionRequired, ProblemTypes.PreconditionRequired,
                    "This update needs an If-Match header.", "Send the ETag of the customer's sensitive record as If-Match.");
            case SensitiveSaveStatus.Stale:
                return IfMatch.Stale();
            case SensitiveSaveStatus.Undecryptable:
                return Problems.Result(StatusCodes.Status500InternalServerError, ProblemTypes.ServerError, "An unexpected error occurred.");
        }

        IfMatch.SetETag(response, saved.RowVersion!);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// The decrypted record. Each decrypted field writes a <c>Read:{field}</c> audit row, and every successful read one
    /// <c>Read:Record</c> row, before anything is returned (fail closed). A customer with nothing
    /// stored is 200 with nulls; a value that fails to decrypt (tampered, or copied from another customer) is a bare 500. Never cached.
    /// </summary>
    private static async Task<IResult> GetSensitiveAsync(Guid id, HttpResponse response, PlatformDbContext db, SensitiveDataService sensitive, CancellationToken ct)
    {
        var read = await sensitive.ReadAsync(db, id, ct);
        switch (read.Status)
        {
            case SensitiveReadStatus.CustomerNotFound:
                return CustomerNotFound();
            case SensitiveReadStatus.Undecryptable:
                return Problems.Result(StatusCodes.Status500InternalServerError, ProblemTypes.ServerError, "An unexpected error occurred.");
        }

        var record = read.Record!;
        response.Headers.CacheControl = "no-store";
        if (record.RowVersion is { } version)
            IfMatch.SetETag(response, version);
        var v = record.Values;
        return TypedResults.Ok(new SensitiveView(v.Ssn, record.SsnLast4, v.DateOfBirth, v.DriverLicenseNumber, v.DriverLicenseState, v.DriverLicenseExpiry));
    }

    /// <summary>Saves; false (and the context's pending changes discarded) when a unique index refused the write (2601/2627).</summary>
    private static async Task<bool> SaveOrConflictAsync(PlatformDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (CustomerService.IsUniqueViolation(e))
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    /// <summary>An enum value by name (case-insensitive); numbers are refused, so only the documented names are accepted.</summary>
    private static T? ParseEnum<T>(string? value) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && char.IsLetter(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), ignoreCase: true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed
            : null;

    private static ContactLabel Label(string? value, ContactLabel fallback, string field, Dictionary<string, string> errors)
    {
        if (value is null)
            return fallback;
        if (ParseEnum<ContactLabel>(value) is { } label)
            return label;
        errors[field] = "Must be Home, Work, Mobile or Other.";
        return fallback;
    }

    /// <summary>400 listing the invalid fields with what is wrong (never the submitted values: they are PII).</summary>
    private static IResult Invalid(Dictionary<string, string> errors) =>
        Problems.Result(StatusCodes.Status400BadRequest, ProblemTypes.ValidationFailed, "The request is not valid.",
            "One or more fields are invalid.", new Dictionary<string, object?> { ["errors"] = errors });

    private static IResult CustomerNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The customer was not found.");

    private static IResult RooftopNotFound() =>
        Problems.Result(StatusCodes.Status404NotFound, ProblemTypes.NotFound, "The rooftop was not found.");
}
