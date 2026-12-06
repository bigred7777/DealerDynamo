using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>An email to add, raw (normalised by the service).</summary>
public sealed record NewEmail(string Address, ContactLabel Label = ContactLabel.Other, bool IsPrimary = false);

/// <summary>A phone to add, raw (normalised by the service).</summary>
public sealed record NewPhone(string Number, ContactLabel Label = ContactLabel.Mobile, bool IsPrimary = false);

public sealed record NewCustomer(
    CustomerType Type, string? FirstName, string? LastName, string? CompanyName, Guid? PrimaryRooftopId,
    IReadOnlyList<NewEmail> Emails, IReadOnlyList<NewPhone> Phones, string? Source = null);

/// <summary>The customer a person was matched to or created as. <see cref="PossibleDuplicate"/> only on a created one.</summary>
public sealed record CustomerFromMatch(Guid CustomerId, bool Created, bool PossibleDuplicate);

/// <summary>A contact point added to a customer, or <see cref="Duplicate"/> when the customer already has it.</summary>
public sealed record ContactPointAdded(Guid? Id, bool Duplicate);

/// <summary>A consent row appended, or the field errors that refused it.</summary>
public sealed record ConsentRecorded(Guid? Id, IReadOnlyDictionary<string, string> Errors);

/// <summary>
/// Customer writes (crm only). Every method adds to <paramref name="db"/>'s change tracker and does NOT save: the caller owns the
/// unit of work, so lead processing (Plan 3 Task 7) can match, create, route and enqueue in one transaction. Contact points are
/// stored normalised (<see cref="ContactPoints"/>); at most one primary email and one primary phone per customer.
/// </summary>
public sealed class CustomerService(TimeProvider time)
{
    private const int NameMaxLength = 100;
    private const int CompanyMaxLength = 200;

    /// <summary>Field errors for a customer created through the API (keys like <c>emails[1].address</c>); empty when valid.</summary>
    public static IReadOnlyDictionary<string, string> Validate(NewCustomer input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Enum.IsDefined(input.Type))
            errors["type"] = "Must be Individual or Business.";
        else if (input.Type == CustomerType.Business && Clean(input.CompanyName) is null)
            errors["companyName"] = "A business customer needs a company name.";
        else if (input.Type == CustomerType.Individual && Clean(input.FirstName) is null && Clean(input.LastName) is null)
            errors["lastName"] = "An individual customer needs a first or last name.";
        if (Clean(input.FirstName)?.Length > NameMaxLength)
            errors["firstName"] = $"At most {NameMaxLength} characters.";
        if (Clean(input.LastName)?.Length > NameMaxLength)
            errors["lastName"] = $"At most {NameMaxLength} characters.";
        if (Clean(input.CompanyName)?.Length > CompanyMaxLength)
            errors["companyName"] = $"At most {CompanyMaxLength} characters.";

        var emails = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < input.Emails.Count; i++)
        {
            var email = ContactPoints.NormalizeEmail(input.Emails[i].Address ?? "");
            if (email is null)
                errors[$"emails[{i}].address"] = "Not a valid email address.";
            else if (!emails.Add(email))
                errors[$"emails[{i}].address"] = "Listed more than once.";
            if (!Enum.IsDefined(input.Emails[i].Label))
                errors[$"emails[{i}].label"] = "Must be Home, Work, Mobile or Other.";
        }

        var phones = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < input.Phones.Count; i++)
        {
            var phone = ContactPoints.NormalizePhone(input.Phones[i].Number ?? "");
            if (phone is null)
                errors[$"phones[{i}].number"] = "Not a valid phone number.";
            else if (!phones.Add(phone))
                errors[$"phones[{i}].number"] = "Listed more than once.";
            if (!Enum.IsDefined(input.Phones[i].Label))
                errors[$"phones[{i}].label"] = "Must be Home, Work, Mobile or Other.";
        }

        if (input.Emails.Count(e => e.IsPrimary) > 1)
            errors["emails"] = "At most one primary email.";
        if (input.Phones.Count(p => p.IsPrimary) > 1)
            errors["phones"] = "At most one primary phone.";
        return errors;
    }

    /// <summary>
    /// Adds a new customer exactly as given (no matching: staff decided it is a new customer). Throws when
    /// <see cref="Validate"/> reports errors: callers validate first and answer 400. With no primary flagged, the first email and
    /// the first phone become primary.
    /// </summary>
    public Customer Create(PlatformDbContext db, NewCustomer input)
    {
        ArgumentNullException.ThrowIfNull(db);
        var errors = Validate(input);
        if (errors.Count > 0)
            throw new ArgumentException("Invalid customer: " + string.Join(", ", errors.Keys), nameof(input));
        return AddCustomer(db, input, possibleDuplicate: false,
            [.. input.Emails.Select(e => e with { Address = ContactPoints.NormalizeEmail(e.Address)! })],
            [.. input.Phones.Select(p => p with { Number = ContactPoints.NormalizePhone(p.Number)! })]);
    }

    /// <summary>
    /// Lead-style intake: matches the person (<see cref="CustomerMatcher"/>, on the primary or else first valid email and phone).
    /// A unique match is reused, and gets the contact points it lacks (primary only if it has none of that kind). Otherwise a new
    /// customer is created; when the match was ambiguous it is flagged <see cref="Customer.PossibleDuplicate"/> so nothing attaches
    /// to the wrong person. Lenient on purpose: contact points that do not normalise are skipped (the raw lead is kept elsewhere).
    /// </summary>
    public async Task<CustomerFromMatch> CreateFromMatchAsync(PlatformDbContext db, NewCustomer input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(input);
        var emails = input.Emails
            .Select(e => e with { Address = ContactPoints.NormalizeEmail(e.Address ?? "")! })
            .Where(e => e.Address is not null).DistinctBy(e => e.Address).ToList();
        var phones = input.Phones
            .Select(p => p with { Number = ContactPoints.NormalizePhone(p.Number ?? "")! })
            .Where(p => p.Number is not null).DistinctBy(p => p.Number).ToList();

        var match = await CustomerMatcher.MatchAsync(db, new MatchInput(
            emails.OrderByDescending(e => e.IsPrimary).FirstOrDefault()?.Address,
            phones.OrderByDescending(p => p.IsPrimary).FirstOrDefault()?.Number,
            input.FirstName, input.LastName), ct);

        if (match.CustomerId is { } existing)
        {
            var haveEmails = await db.Set<CustomerEmail>().Where(e => e.CustomerId == existing).Select(e => new { e.Address, e.IsPrimary }).ToListAsync(ct);
            var havePhones = await db.Set<CustomerPhone>().Where(p => p.CustomerId == existing).Select(p => new { p.Number, p.IsPrimary }).ToListAsync(ct);
            var tenantId = TenantOf(db);
            var emailPrimary = haveEmails.Any(e => e.IsPrimary);
            foreach (var email in emails.Where(e => haveEmails.All(h => h.Address != e.Address)))
            {
                db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = existing, Address = email.Address, Label = email.Label, IsPrimary = !emailPrimary });
                emailPrimary = true;
            }

            var phonePrimary = havePhones.Any(p => p.IsPrimary);
            foreach (var phone in phones.Where(p => havePhones.All(h => h.Number != p.Number)))
            {
                db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = existing, Number = phone.Number, Label = phone.Label, IsPrimary = !phonePrimary });
                phonePrimary = true;
            }

            return new CustomerFromMatch(existing, false, false);
        }

        var created = AddCustomer(db, input, match.Ambiguous, emails, phones);
        return new CustomerFromMatch(created.Id, true, match.Ambiguous);
    }

    /// <summary>Adds an email to the customer (not checked to exist: callers load it first). A new primary demotes the old one.</summary>
    public async Task<ContactPointAdded> AddEmailAsync(PlatformDbContext db, Guid customerId, NewEmail input, CancellationToken ct)
    {
        var address = ContactPoints.NormalizeEmail(input.Address) ?? throw new ArgumentException("Not a valid email address.", nameof(input));
        var existing = await db.Set<CustomerEmail>().Where(e => e.CustomerId == customerId).ToListAsync(ct);
        if (existing.Any(e => e.Address == address))
            return new ContactPointAdded(null, true);
        var primary = input.IsPrimary || existing.All(e => !e.IsPrimary);
        if (primary)
            existing.ForEach(e => e.IsPrimary = false);
        var row = new CustomerEmail { TenantId = TenantOf(db), CustomerId = customerId, Address = address, Label = input.Label, IsPrimary = primary };
        db.Add(row);
        return new ContactPointAdded(row.Id, false);
    }

    /// <summary>Adds a phone to the customer (not checked to exist: callers load it first). A new primary demotes the old one.</summary>
    public async Task<ContactPointAdded> AddPhoneAsync(PlatformDbContext db, Guid customerId, NewPhone input, CancellationToken ct)
    {
        var number = ContactPoints.NormalizePhone(input.Number) ?? throw new ArgumentException("Not a valid phone number.", nameof(input));
        var existing = await db.Set<CustomerPhone>().Where(p => p.CustomerId == customerId).ToListAsync(ct);
        if (existing.Any(p => p.Number == number))
            return new ContactPointAdded(null, true);
        var primary = input.IsPrimary || existing.All(p => !p.IsPrimary);
        if (primary)
            existing.ForEach(p => p.IsPrimary = false);
        var row = new CustomerPhone { TenantId = TenantOf(db), CustomerId = customerId, Number = number, Label = input.Label, IsPrimary = primary };
        db.Add(row);
        return new ContactPointAdded(row.Id, false);
    }

    /// <summary>
    /// Appends a consent row (consent is append-only: the database grants dp_app no UPDATE or DELETE on it). The contact point is
    /// normalised for its channel (Email: an email; Sms and Call: a phone) and must be a current contact point of the customer.
    /// <see cref="ContactConsent.CapturedAt"/> is now.
    /// </summary>
    public async Task<ConsentRecorded> RecordConsentAsync(
        PlatformDbContext db, Guid customerId, ContactChannel channel, string contactPoint, ConsentStatus status, string source,
        string? evidenceRef, CancellationToken ct)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Enum.IsDefined(channel))
            errors["channel"] = "Must be Call, Sms or Email.";
        if (!Enum.IsDefined(status))
            errors["status"] = "Must be OptIn or OptOut.";
        var cleanSource = Clean(source);
        if (cleanSource is null || cleanSource.Length > 100)
            errors["source"] = "Required, at most 100 characters.";
        var evidence = Clean(evidenceRef);
        if (evidence?.Length > 400)
            errors["evidenceRef"] = "At most 400 characters.";

        string? point = null;
        if (Enum.IsDefined(channel))
        {
            point = channel == ContactChannel.Email ? ContactPoints.NormalizeEmail(contactPoint ?? "") : ContactPoints.NormalizePhone(contactPoint ?? "");
            var belongs = point is not null && (channel == ContactChannel.Email
                ? await db.Set<CustomerEmail>().AnyAsync(e => e.CustomerId == customerId && e.Address == point, ct)
                : await db.Set<CustomerPhone>().AnyAsync(p => p.CustomerId == customerId && p.Number == point, ct));
            if (!belongs)
                errors["contactPoint"] = channel == ContactChannel.Email
                    ? "Must be one of the customer's email addresses."
                    : "Must be one of the customer's phone numbers.";
        }

        if (errors.Count > 0)
            return new ConsentRecorded(null, errors);

        var row = new ContactConsent
        {
            TenantId = TenantOf(db), CustomerId = customerId, Channel = channel, ContactPoint = point!, Status = status,
            Source = cleanSource!, EvidenceRef = evidence, CapturedAt = time.GetUtcNow().UtcDateTime,
        };
        db.Add(row);
        return new ConsentRecorded(row.Id, errors);
    }

    private static Customer AddCustomer(PlatformDbContext db, NewCustomer input, bool possibleDuplicate, List<NewEmail> emails, List<NewPhone> phones)
    {
        var tenantId = TenantOf(db);
        var customer = new Customer
        {
            TenantId = tenantId, Type = input.Type, FirstName = Clean(input.FirstName), LastName = Clean(input.LastName),
            CompanyName = Clean(input.CompanyName), PrimaryRooftopId = input.PrimaryRooftopId, Source = Clean(input.Source),
            LifecycleStage = LifecycleStage.Prospect, PossibleDuplicate = possibleDuplicate,
        };
        db.Add(customer);

        var emailPrimary = emails.FindIndex(e => e.IsPrimary) is var e0 and >= 0 ? e0 : 0;
        for (var i = 0; i < emails.Count; i++)
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = emails[i].Address, Label = emails[i].Label, IsPrimary = i == emailPrimary });
        var phonePrimary = phones.FindIndex(p => p.IsPrimary) is var p0 and >= 0 ? p0 : 0;
        for (var i = 0; i < phones.Count; i++)
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = phones[i].Number, Label = phones[i].Label, IsPrimary = i == phonePrimary });
        return customer;
    }

    private static Guid TenantOf(PlatformDbContext db) =>
        db.Tenant.TenantId ?? throw new InvalidOperationException("Customer writes need a tenant context.");

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
