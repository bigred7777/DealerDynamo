using System.Linq.Expressions;
using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Service;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Reporting;

// CRM daily work Task 1 (design 6.10): the enumerations travel as their names (VehicleRelationship, DealType, DealStatus, BuyerRole, RoStatus),
// as every other CRM answer; the API's JSON options have no string-enum converter, so an enum member would be sent as a number.

/// <param name="Relationship">A <see cref="VehicleRelationship"/> name.</param>
public sealed record CustomerVehicleView(
    Guid Id, Guid VehicleId, string? Vin, int Year, string Make, string Model, string? Trim, string Relationship,
    DateOnly? FromDate, DateOnly? ToDate);

/// <param name="Type">A <see cref="DealType"/> name.</param>
/// <param name="Status">A <see cref="DealStatus"/> name.</param>
/// <param name="Role">The customer's <see cref="BuyerRole"/> name on the deal.</param>
public sealed record CustomerDealView(
    Guid Id, Guid RooftopId, string DealNumber, string Type, string Status, string Role, DateTime CreatedAt,
    DateTime? ContractedAt, DateTime? DeliveredAt);

/// <param name="Status">A <see cref="RoStatus"/> name.</param>
public sealed record CustomerRepairOrderView(
    Guid Id, Guid RooftopId, string RONumber, Guid VehicleId, string Status, DateTime OpenedAt, DateTime? ClosedAt);

/// <summary>
/// The CRM module's only window onto <c>inventory</c>, <c>sales</c> and <c>service</c> (module boundary, spec 5.2): read-only,
/// <c>AsNoTracking</c>, over the request's or message's <see cref="PlatformDbContext"/> (RLS: its tenant only). Rooftop-owned rows
/// are limited to the <c>rooftops</c> the caller passes (the user's allowed rooftops for the matching permission); an empty set
/// yields nothing. Newest first.
/// </summary>
public sealed class CrmReadQueries(PlatformDbContext db)
{
    /// <summary>The customer's garage: current and past vehicles (tenant-wide: a vehicle belongs to no rooftop).</summary>
    public async Task<IReadOnlyList<CustomerVehicleView>> VehiclesFor(Guid customerId, CancellationToken ct = default)
    {
        var rows = await (
                from cv in db.Set<CustomerVehicle>().AsNoTracking()
                join v in db.Set<Vehicle>().AsNoTracking() on cv.VehicleId equals v.Id
                where cv.CustomerId == customerId
                orderby cv.ToDate == null descending, v.Year descending, cv.Id
                select new { cv.Id, VehicleId = v.Id, v.Vin, v.Year, v.Make, v.Model, v.Trim, cv.Relationship, cv.FromDate, cv.ToDate })
            .ToListAsync(ct);
        // Names are taken in memory, after the query: the SQL never depends on how EF would translate an enum's ToString.
        return [.. rows.Select(r => new CustomerVehicleView(r.Id, r.VehicleId, r.Vin, r.Year, r.Make, r.Model, r.Trim, r.Relationship.ToString(), r.FromDate, r.ToDate))];
    }

    /// <summary>Deals at <paramref name="rooftops"/> on which the customer is a buyer, co-buyer or guarantor.</summary>
    public async Task<IReadOnlyList<CustomerDealView>> DealsFor(Guid customerId, IReadOnlyCollection<Guid> rooftops, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rooftops);
        if (rooftops.Count == 0)
            return [];
        var allowed = rooftops.ToList();
        var rows = await (
                from buyer in db.Set<DealBuyer>().AsNoTracking()
                join deal in db.Set<Deal>().AsNoTracking() on buyer.DealId equals deal.Id
                where buyer.CustomerId == customerId && allowed.Contains(deal.RooftopId)
                orderby deal.CreatedAt descending, deal.Id
                select new { deal.Id, deal.RooftopId, deal.DealNumber, deal.Type, deal.Status, buyer.Role, deal.CreatedAt, deal.ContractedAt, deal.DeliveredAt })
            .ToListAsync(ct);
        return [.. rows.Select(r => new CustomerDealView(r.Id, r.RooftopId, r.DealNumber, r.Type.ToString(), r.Status.ToString(), r.Role.ToString(), r.CreatedAt,
            r.ContractedAt, r.DeliveredAt))];
    }

    /// <summary>Repair orders at <paramref name="rooftops"/> written for the customer.</summary>
    public async Task<IReadOnlyList<CustomerRepairOrderView>> RepairOrdersFor(Guid customerId, IReadOnlyCollection<Guid> rooftops, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rooftops);
        if (rooftops.Count == 0)
            return [];
        var allowed = rooftops.ToList();
        var rows = await db.Set<RepairOrder>().AsNoTracking()
            .Where(ro => ro.CustomerId == customerId && allowed.Contains(ro.RooftopId))
            .OrderByDescending(ro => ro.OpenedAt).ThenBy(ro => ro.Id)
            .Select(ro => new { ro.Id, ro.RooftopId, ro.RONumber, ro.VehicleId, ro.Status, ro.OpenedAt, ro.ClosedAt })
            .ToListAsync(ct);
        return [.. rows.Select(r => new CustomerRepairOrderView(r.Id, r.RooftopId, r.RONumber, r.VehicleId, r.Status.ToString(), r.OpenedAt, r.ClosedAt))];
    }

    // ---- Segment building blocks (Task 16): predicates over crm.Customer that EF translates to SQL subqueries (no client evaluation).
    // The captured queryables are inlined by EF as subqueries of the same context; RLS keeps them to the context's tenant. Deals and
    // repair orders count at every rooftop: a segment is tenant-wide.

    /// <summary>A deal counts as a purchase once Contracted or Booked (not Quote, Pending or Unwound); its date is DeliveredAt, else ContractedAt.</summary>
    private IQueryable<Deal> Purchases() =>
        db.Set<Deal>().AsNoTracking().Where(d => (d.Status == DealStatus.Contracted || d.Status == DealStatus.Booked) && (d.DeliveredAt ?? d.ContractedAt) != null);

    /// <summary>A closed repair order counts as a service visit, dated ClosedAt.</summary>
    private IQueryable<RepairOrder> ServiceVisits() =>
        db.Set<RepairOrder>().AsNoTracking().Where(ro => ro.Status == RoStatus.Closed && ro.ClosedAt != null);

    /// <summary>The customer's last purchase (as buyer, co-buyer or guarantor) is before <paramref name="at"/>: one exists and none is at or after it.</summary>
    public Expression<Func<Customer, bool>> LastPurchaseBefore(DateTime at)
    {
        var buyers = db.Set<DealBuyer>().AsNoTracking();
        var purchases = Purchases();
        return c => buyers.Any(b => b.CustomerId == c.Id && purchases.Any(d => d.Id == b.DealId))
            && !buyers.Any(b => b.CustomerId == c.Id && purchases.Any(d => d.Id == b.DealId && (d.DeliveredAt ?? d.ContractedAt) >= at));
    }

    /// <summary>The customer's last purchase is after <paramref name="at"/>: some purchase is.</summary>
    public Expression<Func<Customer, bool>> LastPurchaseAfter(DateTime at)
    {
        var buyers = db.Set<DealBuyer>().AsNoTracking();
        var purchases = Purchases();
        return c => buyers.Any(b => b.CustomerId == c.Id && purchases.Any(d => d.Id == b.DealId && (d.DeliveredAt ?? d.ContractedAt) > at));
    }

    /// <summary>The customer's last service visit is before <paramref name="at"/>: one exists and none closed at or after it.</summary>
    public Expression<Func<Customer, bool>> LastServiceBefore(DateTime at)
    {
        var visits = ServiceVisits();
        return c => visits.Any(ro => ro.CustomerId == c.Id) && !visits.Any(ro => ro.CustomerId == c.Id && ro.ClosedAt >= at);
    }

    /// <summary>The customer's last service visit is after <paramref name="at"/>.</summary>
    public Expression<Func<Customer, bool>> LastServiceAfter(DateTime at)
    {
        var visits = ServiceVisits();
        return c => visits.Any(ro => ro.CustomerId == c.Id && ro.ClosedAt > at);
    }

    /// <summary>The customer currently owns (Owner, no end date) a vehicle matching <paramref name="vehicle"/>.</summary>
    public Expression<Func<Customer, bool>> OwnsVehicle(Expression<Func<Vehicle, bool>> vehicle)
    {
        ArgumentNullException.ThrowIfNull(vehicle);
        var links = db.Set<CustomerVehicle>().AsNoTracking();
        var vehicles = db.Set<Vehicle>().AsNoTracking().Where(vehicle);
        return c => links.Any(l => l.CustomerId == c.Id && l.Relationship == VehicleRelationship.Owner && l.ToDate == null && vehicles.Any(v => v.Id == l.VehicleId));
    }
}
