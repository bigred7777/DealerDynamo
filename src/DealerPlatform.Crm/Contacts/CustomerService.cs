using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>An email to add, raw (normalised by the service).</summary>
public sealed record NewEmail(string Address, ContactLabel Label = ContactLabel.Other, bool IsPrimary = false)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Label = ").Append(Label).Append(", IsPrimary = ").Append(IsPrimary);
        return true;
    }
}

/// <summary>A phone to add, raw (normalised by the service).</summary>
public sealed record NewPhone(string Number, ContactLabel Label = ContactLabel.Mobile, bool IsPrimary = false)
{
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Label = ").Append(Label).Append(", IsPrimary = ").Append(IsPrimary);
        return true;
    }
}

public sealed record NewCustomer(
    CustomerType Type, string? FirstName, string? LastName, string? CompanyName, Guid? PrimaryRooftopId,
    IReadOnlyList<NewEmail> Emails, IReadOnlyList<NewPhone> Phones, string? Source = null)
{
    /// <summary>Shape only (final review): names, emails and phones are personal data.</summary>
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append("Type = ").Append(Type).Append(", PrimaryRooftopId = ").Append(PrimaryRooftopId).Append(", Emails = ").Append(Emails.Count)
            .Append(", Phones = ").Append(Phones.Count);
        return true;
    }
}

/// <summary>The customer a person was matched to or created as. <see cref="PossibleDuplicate"/> only on a created one.</summary>
public sealed record CustomerFromMatch(Guid CustomerId, bool Created, bool PossibleDuplicate);

/// <summary>A contact point added to a customer, or <see cref="Duplicate"/> when the customer already has it.</summary>
public sealed record ContactPointAdded(Guid? Id, bool Duplicate);

/// <summary>
/// A consent row appended, or the field errors that refused it, or <see cref="Refused"/> (<see cref="CustomerService.OptedOutRefusal"/>:
/// the point's latest row is an opt-out and this opt-in may not override it).
/// </summary>
public sealed record ConsentRecorded(Guid? Id, IReadOnlyDictionary<string, string> Errors, string? Refused = null);

/// <summary>
/// Customer writes (crm only). The caller owns the unit of work (lead processing, Plan 3 Task 7, matches, creates, routes and
/// enqueues in one transaction): methods add to <c>db</c>'s change tracker and leave saving to the caller, except where a method
/// says it writes immediately (always inside the caller's transaction when there is one). Contact points are stored normalised
/// (<see cref="ContactPoints"/>). The database enforces one live copy of a point per customer and one live primary email and phone
/// per customer (filtered unique indexes): a violation surfaces as <see cref="DbUpdateException"/>/<see cref="SqlException"/>
/// 2601 or 2627 (<see cref="IsUniqueViolation"/>), which the API answers 409.
/// </summary>
public sealed class CustomerService(TimeProvider time)
{
    /// <summary><see cref="ConsentRecorded.Refused"/> when a staff-asserted opt-in meets an opt-out (final review I2).</summary>
    public const string OptedOutRefusal = "opted-out";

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
    /// A unique match is reused, and gets the contact points it lacks (primary only if it has none of that kind), WRITTEN
    /// IMMEDIATELY and idempotently: a point another transaction added concurrently (unique violation) is treated as already
    /// present, so concurrent leads for one customer never fail on it. Otherwise a new customer is created (added, not saved); when the match was ambiguous it is flagged <see cref="Customer.PossibleDuplicate"/> so nothing attaches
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
            // Written now, one idempotent statement per point: concurrent leads for the same customer may bring the same new point.
            // Lock order: emails then phones, each sorted by normalised value (ordinal), so two transactions bringing the same new
            // points in a different order take their key locks in the same order and queue instead of deadlocking.
            foreach (var email in emails.OrderBy(e => e.Address, StringComparer.Ordinal))
                await AddPointIfMissingAsync(db, "CustomerEmail", "Address", existing, email.Address, email.Label, ct);
            foreach (var phone in phones.OrderBy(p => p.Number, StringComparer.Ordinal))
                await AddPointIfMissingAsync(db, "CustomerPhone", "Number", existing, phone.Number, phone.Label, ct);
            return new CustomerFromMatch(existing, false, false);
        }

        var created = AddCustomer(db, input, match.Ambiguous, emails, phones);
        return new CustomerFromMatch(created.Id, true, match.Ambiguous);
    }

    /// <summary>
    /// Adds an email to the customer (not checked to exist: callers load it first). A new primary demotes the old one, and that
    /// demotion is WRITTEN IMMEDIATELY (ExecuteUpdate) because EF does not order the UPDATE before the INSERT within one save and
    /// the one-primary index would refuse the pair: run it inside a transaction so a failed save undoes the demotion. A point the
    /// customer already has answers <see cref="ContactPointAdded.Duplicate"/>; one added concurrently fails the caller's save with
    /// a unique violation.
    /// </summary>
    public async Task<ContactPointAdded> AddEmailAsync(PlatformDbContext db, Guid customerId, NewEmail input, CancellationToken ct)
    {
        var address = ContactPoints.NormalizeEmail(input.Address) ?? throw new ArgumentException("Not a valid email address.", nameof(input));
        var existing = await db.Set<CustomerEmail>().AsNoTracking().Where(e => e.CustomerId == customerId)
            .Select(e => new { e.Address, e.IsPrimary }).ToListAsync(ct);
        if (existing.Any(e => e.Address == address))
            return new ContactPointAdded(null, true);
        var primary = input.IsPrimary || existing.All(e => !e.IsPrimary);
        if (primary && existing.Any(e => e.IsPrimary))
        {
            var now = time.GetUtcNow().UtcDateTime;
            var user = db.Tenant.UserId;
            await db.Set<CustomerEmail>().Where(e => e.CustomerId == customerId && e.IsPrimary)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.IsPrimary, false).SetProperty(e => e.UpdatedAt, now).SetProperty(e => e.UpdatedBy, user), ct);
        }

        var row = new CustomerEmail { TenantId = TenantOf(db), CustomerId = customerId, Address = address, Label = input.Label, IsPrimary = primary };
        db.Add(row);
        return new ContactPointAdded(row.Id, false);
    }

    /// <summary>
    /// Adds a phone to the customer (not checked to exist: callers load it first). A new primary demotes the old one, and that
    /// demotion is WRITTEN IMMEDIATELY (ExecuteUpdate) because EF does not order the UPDATE before the INSERT within one save and
    /// the one-primary index would refuse the pair: run it inside a transaction so a failed save undoes the demotion. A point the
    /// customer already has answers <see cref="ContactPointAdded.Duplicate"/>; one added concurrently fails the caller's save with
    /// a unique violation.
    /// </summary>
    public async Task<ContactPointAdded> AddPhoneAsync(PlatformDbContext db, Guid customerId, NewPhone input, CancellationToken ct)
    {
        var number = ContactPoints.NormalizePhone(input.Number) ?? throw new ArgumentException("Not a valid phone number.", nameof(input));
        var existing = await db.Set<CustomerPhone>().AsNoTracking().Where(e => e.CustomerId == customerId)
            .Select(e => new { e.Number, e.IsPrimary }).ToListAsync(ct);
        if (existing.Any(e => e.Number == number))
            return new ContactPointAdded(null, true);
        var primary = input.IsPrimary || existing.All(e => !e.IsPrimary);
        if (primary && existing.Any(e => e.IsPrimary))
        {
            var now = time.GetUtcNow().UtcDateTime;
            var user = db.Tenant.UserId;
            await db.Set<CustomerPhone>().Where(e => e.CustomerId == customerId && e.IsPrimary)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.IsPrimary, false).SetProperty(e => e.UpdatedAt, now).SetProperty(e => e.UpdatedBy, user), ct);
        }

        var row = new CustomerPhone { TenantId = TenantOf(db), CustomerId = customerId, Number = number, Label = input.Label, IsPrimary = primary };
        db.Add(row);
        return new ContactPointAdded(row.Id, false);
    }

    /// <summary>
    /// Appends a consent row (consent is append-only: the database grants dp_app no UPDATE or DELETE on it). The contact point is
    /// normalised for its channel (Email: an email; Sms and Call: a phone) and must be a current contact point of the customer.
    /// <see cref="ContactConsent.CapturedAt"/> is <paramref name="capturedAt"/> when given (when the customer gave it, e.g. a web form's
    /// checkbox; never later than now, so a future-dated claim cannot outrank later consent changes), else now.
    /// <paramref name="basis"/> is how the consent was obtained (R31) and <paramref name="capturedBy"/> who captured it (Plan 4 Task 8); both
    /// are always chosen by the calling code path, never by an API caller.
    /// <para>
    /// <b>OptOut always wins (U2, final review I2).</b> The point's consent lock (<see cref="ContactPointLock"/>) is taken, so this needs
    /// the caller's transaction. An <c>OptIn</c> that the customer did not give themselves in a way we can show (anything but
    /// <c>InboundInitiated</c>, or <c>Written</c> with an <c>EvidenceRef</c>: R31/R32) is refused with <see cref="OptedOutRefusal"/> when the
    /// point's latest row is an <c>OptOut</c>: staff cannot undo a customer's STOP on their own word. A <c>ThirdPartyLead</c> opt-in (Plan 4
    /// Task 8) never counts as given by the customer to the dealer, so it never overrides an opt-out either.
    /// </para>
    /// </summary>
    public async Task<ConsentRecorded> RecordConsentAsync(
        PlatformDbContext db, Guid customerId, ContactChannel channel, string contactPoint, ConsentStatus status, ConsentBasis basis, string source,
        string? evidenceRef, ConsentCapturedBy capturedBy, CancellationToken ct, DateTime? capturedAt = null)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Enum.IsDefined(channel))
            errors["channel"] = "Must be Call, Sms or Email.";
        if (!Enum.IsDefined(basis))
            errors["basis"] = "Must be Written, Verbal or InboundInitiated.";
        if (!Enum.IsDefined(status))
            errors["status"] = "Must be OptIn or OptOut.";
        if (!Enum.IsDefined(capturedBy))
            throw new ArgumentOutOfRangeException(nameof(capturedBy), "Unknown CapturedBy.");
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

        await ContactPointLock.AcquireAsync(db, channel, point!, ct);
        var customerGiven = capturedBy == ConsentCapturedBy.Dealer
                            && (basis == ConsentBasis.InboundInitiated || (basis == ConsentBasis.Written && evidence is not null));
        if (status == ConsentStatus.OptIn && !customerGiven)
        {
            var latest = await ConsentQueries.LatestPerContactPoint(db.Set<ContactConsent>().Where(c => c.Channel == channel && c.ContactPoint == point))
                .AsNoTracking().Select(c => (ConsentStatus?)c.Status).FirstOrDefaultAsync(ct);
            if (latest == ConsentStatus.OptOut)
                return new ConsentRecorded(null, errors, OptedOutRefusal);
        }

        var row = new ContactConsent
        {
            TenantId = TenantOf(db), CustomerId = customerId, Channel = channel, ContactPoint = point!, Status = status,
            Source = cleanSource!, EvidenceRef = evidence, Basis = basis, CapturedBy = capturedBy, CapturedAt = ConsentTime(capturedAt),
        };
        db.Add(row);
        // Plan 4 Task 11 (spec 7.4): a Written email opt-in the dealer captured lifts the provider's unsubscribe and bounce suppressions, after
        // commit (outbox, ids only). A third party's opt-in never does (it never counts as given by the customer to the dealer).
        // User decision 5: the same opt-in clears the address's undeliverable flag on every point of the tenant, in this transaction (set-based,
        // written now; the consent row commits with it or neither does).
        if (channel == ContactChannel.Email && status == ConsentStatus.OptIn && basis == ConsentBasis.Written && capturedBy == ConsentCapturedBy.Dealer)
        {
            db.Outbox.Enqueue(Contracts.CrmEvents.EmailSuppressionSync, new Contracts.EmailSuppressionSyncEvent(row.Id));
            await UndeliverableEmails.ClearForAddressAsync(db, point!, time.GetUtcNow().UtcDateTime, ct);
        }
        return new ConsentRecorded(row.Id, errors);
    }

    /// <summary>
    /// Appends a consent row for a contact point itself (Task 12: inbound keywords and phrases, possible-revocation resolutions and the
    /// "customer asked to stop" button): <paramref name="normalizedPoint"/> is already normalised for <paramref name="channel"/>, and
    /// <paramref name="customerId"/> is the customer it belongs to when there is exactly one, else null (an unknown or shared number's
    /// STOP still opts the number out). Not checked against the customer's points: consent belongs to the point. <paramref name="basis"/>
    /// and <paramref name="capturedBy"/> are always chosen by the calling code path (R31, Plan 4 Task 8). Captured now. Added to the change
    /// tracker; the caller saves.
    /// </summary>
    public ContactConsent RecordPointConsent(
        PlatformDbContext db, Guid? customerId, ContactChannel channel, string normalizedPoint, ConsentStatus status, ConsentBasis basis,
        string source, string? evidenceRef, ConsentCapturedBy capturedBy)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        if (!Enum.IsDefined(channel) || !Enum.IsDefined(status) || !Enum.IsDefined(basis) || !Enum.IsDefined(capturedBy))
            throw new ArgumentException("Unknown channel, status, basis or captured-by.");
        var row = new ContactConsent
        {
            TenantId = TenantOf(db), CustomerId = customerId, Channel = channel, ContactPoint = normalizedPoint, Status = status,
            Source = source.Length > 100 ? source[..100] : source, EvidenceRef = evidenceRef is { Length: > 400 } ? evidenceRef[..400] : evidenceRef,
            Basis = basis, CapturedBy = capturedBy, CapturedAt = time.GetUtcNow().UtcDateTime,
        };
        db.Add(row);
        return row;
    }

    private DateTime ConsentTime(DateTime? capturedAt)
    {
        var now = time.GetUtcNow().UtcDateTime;
        if (capturedAt is not { } at)
            return now;
        var utc = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : DateTime.SpecifyKind(at, DateTimeKind.Utc);
        return utc > now ? now : utc;
    }

    /// <summary>A unique-index violation (SQL Server 2601/2627), directly or wrapped by EF.</summary>
    public static bool IsUniqueViolation(Exception e) =>
        e is SqlException { Number: 2601 or 2627 } || e.InnerException is SqlException { Number: 2601 or 2627 };

    /// <summary>
    /// Inserts a contact point for an existing customer unless it already has it (live), as primary only when the customer has no
    /// live primary of that kind. A unique violation from a concurrent writer (same point, or another primary) is absorbed: the
    /// point is then present, or is retried once as a non-primary. Runs in the caller's transaction, if any, through EF's
    /// connection (so the tenant's SESSION_CONTEXT and RLS apply). Table and column names are constants, never input.
    /// </summary>
    private async Task AddPointIfMissingAsync(
        PlatformDbContext db, string table, string column, Guid customerId, string value, ContactLabel label, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var insert = $"""
            INSERT crm.{table} (Id, TenantId, CustomerId, Label, IsPrimary, {column}, IsDeleted, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
            VALUES (NEWID(), @t, @c, @label, @primary, @value, 0, @now, @now, @user, @user);
            """;
        var exists = $"EXISTS (SELECT 1 FROM crm.{table} WHERE TenantId = @t AND CustomerId = @c AND {column} = @value AND IsDeleted = 0)";
        var sql = $"""
            DECLARE @primary bit = IIF(EXISTS (SELECT 1 FROM crm.{table} WHERE TenantId = @t AND CustomerId = @c AND IsPrimary = 1 AND IsDeleted = 0), 0, 1);
            IF NOT {exists}
            BEGIN
                BEGIN TRY
                    {insert}
                END TRY
                BEGIN CATCH
                    IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
                    IF @primary = 1 AND NOT {exists}
                    BEGIN
                        SET @primary = 0;
                        BEGIN TRY
                            {insert}
                        END TRY
                        BEGIN CATCH
                            IF ERROR_NUMBER() NOT IN (2601, 2627) OR XACT_STATE() = -1 THROW;
                        END CATCH
                    END
                END CATCH
            END
            """;
        await db.Database.ExecuteSqlRawAsync(sql, [
            new SqlParameter("@t", TenantOf(db)), new SqlParameter("@c", customerId), new SqlParameter("@label", label.ToString()),
            new SqlParameter("@value", value), new SqlParameter("@now", System.Data.SqlDbType.DateTime2) { Value = now },
            new SqlParameter("@user", (object?)db.Tenant.UserId ?? DBNull.Value),
        ], ct);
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
