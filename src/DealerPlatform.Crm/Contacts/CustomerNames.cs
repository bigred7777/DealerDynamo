using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Contacts;

/// <summary>
/// The name a list row shows for a customer (CRM daily work, design 6.3). The web app keeps the same rule for answers that carry raw names
/// (the customer list and the customer page). Customer names are plain columns: reading them needs no key.
/// </summary>
public static class CustomerNames
{
    /// <summary>
    /// A business: its company name, else "First Last". A person: "First Last", else the company name. Each part is trimmed, a blank part
    /// counts as missing, and the parts are joined by one space. Null when there is no name at all.
    /// </summary>
    public static string? Display(CustomerType type, string? firstName, string? lastName, string? companyName)
    {
        var company = Clean(companyName);
        var person = string.Join(' ', new[] { Clean(firstName), Clean(lastName) }.OfType<string>());
        var personName = person.Length > 0 ? person : null;
        return type == CustomerType.Business ? company ?? personName : personName ?? company;
    }

    /// <summary>
    /// The display names of <paramref name="customerIds"/> in one query (none for an empty set). A customer that is not found (deleted) or has
    /// no name is absent. The caller passes only ids of rows it may already show: customers belong to the whole dealership.
    /// </summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> OfAsync(PlatformDbContext db, IReadOnlyCollection<Guid> customerIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(customerIds);
        var ids = customerIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();
        var rows = await db.Set<Customer>().AsNoTracking().Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Type, c.FirstName, c.LastName, c.CompanyName })
            .ToListAsync(ct);
        var names = new Dictionary<Guid, string>(rows.Count);
        foreach (var c in rows)
            if (Display(c.Type, c.FirstName, c.LastName, c.CompanyName) is { } name)
                names[c.Id] = name;
        return names;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
