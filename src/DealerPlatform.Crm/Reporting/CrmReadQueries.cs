using DealerPlatform.Data;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Service;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Reporting;

public sealed record CustomerVehicleView(
    Guid Id, Guid VehicleId, string? Vin, int Year, string Make, string Model, string? Trim, VehicleRelationship Relationship,
    DateOnly? FromDate, DateOnly? ToDate);

public sealed record CustomerDealView(
    Guid Id, Guid RooftopId, string DealNumber, DealType Type, DealStatus Status, BuyerRole Role, DateTime CreatedAt,
    DateTime? ContractedAt, DateTime? DeliveredAt);

public sealed record CustomerRepairOrderView(
    Guid Id, Guid RooftopId, string RONumber, Guid VehicleId, RoStatus Status, DateTime OpenedAt, DateTime? ClosedAt);

/// <summary>
/// The CRM module's only window onto <c>inventory</c>, <c>sales</c> and <c>service</c> (module boundary, spec 5.2): read-only,
/// <c>AsNoTracking</c>, over the request's or message's <see cref="PlatformDbContext"/> (RLS: its tenant only). Rooftop-owned rows
/// are limited to the <c>rooftops</c> the caller passes (the user's allowed rooftops for the matching permission); an empty set
/// yields nothing. Newest first.
/// </summary>
public sealed class CrmReadQueries(PlatformDbContext db)
{
    /// <summary>The customer's garage: current and past vehicles (tenant-wide: a vehicle belongs to no rooftop).</summary>
    public async Task<IReadOnlyList<CustomerVehicleView>> VehiclesFor(Guid customerId, CancellationToken ct = default) =>
        await (
                from cv in db.Set<CustomerVehicle>().AsNoTracking()
                join v in db.Set<Vehicle>().AsNoTracking() on cv.VehicleId equals v.Id
                where cv.CustomerId == customerId
                orderby cv.ToDate == null descending, v.Year descending, cv.Id
                select new CustomerVehicleView(cv.Id, v.Id, v.Vin, v.Year, v.Make, v.Model, v.Trim, cv.Relationship, cv.FromDate, cv.ToDate))
            .ToListAsync(ct);

    /// <summary>Deals at <paramref name="rooftops"/> on which the customer is a buyer, co-buyer or guarantor.</summary>
    public async Task<IReadOnlyList<CustomerDealView>> DealsFor(Guid customerId, IReadOnlyCollection<Guid> rooftops, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rooftops);
        if (rooftops.Count == 0)
            return [];
        var allowed = rooftops.ToList();
        return await (
                from buyer in db.Set<DealBuyer>().AsNoTracking()
                join deal in db.Set<Deal>().AsNoTracking() on buyer.DealId equals deal.Id
                where buyer.CustomerId == customerId && allowed.Contains(deal.RooftopId)
                orderby deal.CreatedAt descending, deal.Id
                select new CustomerDealView(deal.Id, deal.RooftopId, deal.DealNumber, deal.Type, deal.Status, buyer.Role, deal.CreatedAt,
                    deal.ContractedAt, deal.DeliveredAt))
            .ToListAsync(ct);
    }

    /// <summary>Repair orders at <paramref name="rooftops"/> written for the customer.</summary>
    public async Task<IReadOnlyList<CustomerRepairOrderView>> RepairOrdersFor(Guid customerId, IReadOnlyCollection<Guid> rooftops, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rooftops);
        if (rooftops.Count == 0)
            return [];
        var allowed = rooftops.ToList();
        return await db.Set<RepairOrder>().AsNoTracking()
            .Where(ro => ro.CustomerId == customerId && allowed.Contains(ro.RooftopId))
            .OrderByDescending(ro => ro.OpenedAt).ThenBy(ro => ro.Id)
            .Select(ro => new CustomerRepairOrderView(ro.Id, ro.RooftopId, ro.RONumber, ro.VehicleId, ro.Status, ro.OpenedAt, ro.ClosedAt))
            .ToListAsync(ct);
    }
}
