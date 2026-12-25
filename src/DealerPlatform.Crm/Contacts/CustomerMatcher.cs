using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>Who a lead or inquiry claims to be. Raw values: the matcher normalises them (<see cref="ContactPoints"/>).</summary>
public sealed record MatchInput(string? Email, string? Phone, string? FirstName, string? LastName);

/// <summary><see cref="CustomerId"/> when exactly one customer matched; <see cref="Ambiguous"/> when a rule found several.</summary>
public sealed record MatchResult(Guid? CustomerId, bool Ambiguous);

/// <summary>
/// Finds the existing customer a person is, by normalised contact points, in the context's tenant (RLS). Soft-deleted customers
/// and soft-deleted contact points never match. Rules:
/// <list type="number">
/// <item>Exactly one customer has the normalised email → that customer.</item>
/// <item>No customer has the email (or none was given): exactly one customer has the normalised phone AND the same last name
/// (case-insensitive) → that customer.</item>
/// <item>Several customers have the email (ruling R14): match only when phone + last name identify exactly one of THOSE email
/// candidates; a phone pointing at anyone else, or at several of them, is a conflicting signal.</item>
/// <item>Otherwise, more than one candidate at either rule → <c>Ambiguous</c>, no match: the caller must not attach anything to any
/// of them (Review Focus 1); <see cref="CustomerService.CreateFromMatchAsync"/> creates a new customer flagged
/// <c>PossibleDuplicate</c>.</item>
/// <item>Otherwise no match.</item>
/// </list>
/// A phone alone (no last name) never matches: shared household and business lines are common.
/// </summary>
public static class CustomerMatcher
{
    /// <summary>
    /// Inbound messaging (Task 12): the customer who owns exactly this normalised contact point (an SMS sender's phone or an email
    /// reply's address), with no name rule: <c>CustomerId</c> when exactly one live customer has it, <c>Ambiguous</c> when several do,
    /// neither when none does. <paramref name="normalizedPoint"/> must already be normalised for <paramref name="channel"/>
    /// (<see cref="ContactPoints"/>): Sms (or Call) a phone, Email an address.
    /// </summary>
    public static async Task<MatchResult> MatchContactPointAsync(PlatformDbContext db, ContactChannel channel, string normalizedPoint, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedPoint);
        // Customer joined so its soft-delete filter applies too; two ids tell "one" from "several".
        var candidates = channel == ContactChannel.Email
            ? from e in db.Set<CustomerEmail>() join c in db.Set<Customer>() on e.CustomerId equals c.Id where e.Address == normalizedPoint select c.Id
            : from p in db.Set<CustomerPhone>() join c in db.Set<Customer>() on p.CustomerId equals c.Id where p.Number == normalizedPoint select c.Id;
        var firstTwo = await candidates.Distinct().Take(2).ToListAsync(ct);
        return firstTwo.Count switch
        {
            1 => new MatchResult(firstTwo[0], false),
            > 1 => new MatchResult(null, true),
            _ => new MatchResult(null, false),
        };
    }

    public static async Task<MatchResult> MatchAsync(PlatformDbContext db, MatchInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(input);

        // Rule 1. The email's candidates stay a query (a subquery below), never a materialised list: a placeholder address shared by
        // thousands of customers (noemail@example.com) would otherwise pull every id into an IN list. Two ids tell "one" from "several".
        IQueryable<Guid>? emailCandidates = null;
        var emailAmbiguous = false;
        if (input.Email is { } rawEmail && ContactPoints.NormalizeEmail(rawEmail) is { } email)
        {
            // Customer joined so its soft-delete filter applies too.
            emailCandidates =
                from e in db.Set<CustomerEmail>()
                join c in db.Set<Customer>() on e.CustomerId equals c.Id
                where e.Address == email
                select c.Id;
            var firstTwo = await emailCandidates.Distinct().Take(2).ToListAsync(ct);
            if (firstTwo.Count == 1)
                return new MatchResult(firstTwo[0], false);
            emailAmbiguous = firstTwo.Count > 1;
        }

        if (input.Phone is not { } rawPhone || ContactPoints.NormalizePhone(rawPhone) is not { } phone || string.IsNullOrWhiteSpace(input.LastName))
            return new MatchResult(null, emailAmbiguous);

        var lastName = input.LastName.Trim().ToUpperInvariant();
        var phoneCandidates =
            from p in db.Set<CustomerPhone>()
            join c in db.Set<Customer>() on p.CustomerId equals c.Id
            where p.Number == phone && c.LastName != null && c.LastName.ToUpper() == lastName
            select c.Id;
        if (emailAmbiguous)
            phoneCandidates = phoneCandidates.Where(id => emailCandidates!.Contains(id));
        var byPhone = await phoneCandidates.Distinct().Take(2).ToListAsync(ct);

        if (emailAmbiguous)
        {
            // Rule 3: phone + last name may only choose among the customers sharing the email.
            // byPhone is already limited to the email candidates: customers outside them who share the phone count neither way.
            return byPhone.Count == 1 ? new MatchResult(byPhone[0], false) : new MatchResult(null, true);
        }

        // Rule 2.
        return byPhone.Count switch
        {
            1 => new MatchResult(byPhone[0], false),
            > 1 => new MatchResult(null, true),
            _ => new MatchResult(null, false),
        };
    }
}
