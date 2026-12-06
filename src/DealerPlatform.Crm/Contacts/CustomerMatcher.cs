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
/// and soft-deleted contact points never match. Rules, in order:
/// <list type="number">
/// <item>Exactly one customer has the normalised email → that customer.</item>
/// <item>Otherwise, exactly one customer has the normalised phone AND the same last name (case-insensitive) → that customer.</item>
/// <item>More than one candidate at either rule (and no match from an earlier rule) → <c>Ambiguous</c>, no match: the caller must
/// not attach anything to any of them (Review Focus 1); <see cref="CustomerService.CreateFromMatchAsync"/> creates a new customer
/// flagged <c>PossibleDuplicate</c>.</item>
/// <item>Otherwise no match.</item>
/// </list>
/// A phone alone (no last name) never matches: shared household and business lines are common.
/// </summary>
public static class CustomerMatcher
{
    public static async Task<MatchResult> MatchAsync(PlatformDbContext db, MatchInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(input);
        var ambiguous = false;

        if (input.Email is { } rawEmail && ContactPoints.NormalizeEmail(rawEmail) is { } email)
        {
            // Customer joined so its soft-delete filter applies too. Two rows are enough to know it is not unique.
            var byEmail = await (
                    from e in db.Set<CustomerEmail>()
                    join c in db.Set<Customer>() on e.CustomerId equals c.Id
                    where e.Address == email
                    select c.Id)
                .Distinct().Take(2).ToListAsync(ct);
            if (byEmail.Count == 1)
                return new MatchResult(byEmail[0], false);
            ambiguous = byEmail.Count > 1;
        }

        if (input.Phone is { } rawPhone && ContactPoints.NormalizePhone(rawPhone) is { } phone
            && !string.IsNullOrWhiteSpace(input.LastName))
        {
            var lastName = input.LastName.Trim().ToUpperInvariant();
            var byPhone = await (
                    from p in db.Set<CustomerPhone>()
                    join c in db.Set<Customer>() on p.CustomerId equals c.Id
                    where p.Number == phone && c.LastName != null && c.LastName.ToUpper() == lastName
                    select c.Id)
                .Distinct().Take(2).ToListAsync(ct);
            if (byPhone.Count == 1)
                return new MatchResult(byPhone[0], false);
            ambiguous |= byPhone.Count > 1;
        }

        return new MatchResult(null, ambiguous);
    }
}
