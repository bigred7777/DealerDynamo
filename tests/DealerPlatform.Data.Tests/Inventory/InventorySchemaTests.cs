using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Inventory;

[Collection("sql")]
public class InventorySchemaTests(SqlServerFixture sql)
{
    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static SqlException Sql(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    private static Vehicle NewVehicle(Guid tenant, string? vin) =>
        new() { TenantId = tenant, Vin = vin, Year = 2024, Make = "Toyota", Model = "Camry" };

    private static StockUnit NewUnit(Guid tenant, Guid rooftop, Guid vehicleId, StockStatus status = StockStatus.Available) =>
        new()
        {
            TenantId = tenant, RooftopId = rooftop, VehicleId = vehicleId, StockNumber = "S" + Unique(),
            Condition = VehicleCondition.Used, Status = status, AcquiredAt = DateTime.UtcNow,
            AcquisitionType = AcquisitionType.Purchase
        };

    private async Task<Guid> AddVehicleAsync(Guid tenant, string? vin = null)
    {
        await using var db = As(tenant);
        var v = NewVehicle(tenant, vin);
        db.Add(v);
        await db.SaveChangesAsync();
        return v.Id;
    }

    private async Task<Guid> AddRooftopAsync(Guid tenant)
    {
        await using var db = As(tenant);
        var r = new Rooftop { TenantId = tenant, Name = "Second " + Unique(), DealerCode = "D-" + Unique() };
        db.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    }

    [Fact]
    public async Task Same_vin_twice_in_one_tenant_throws()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var vin = "1HGCM82633A" + Unique()[..6];
        await AddVehicleAsync(t, vin);

        await using var db = As(t);
        db.Add(NewVehicle(t, vin));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Same_vin_in_two_tenants_succeeds()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inv A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Inv B " + Unique());
        var vin = "1HGCM82633A" + Unique()[..6];
        await AddVehicleAsync(a, vin);
        await AddVehicleAsync(b, vin);

        await using var db = As(b);
        Assert.Equal(1, await db.Set<Vehicle>().CountAsync(v => v.Vin == vin));
    }

    [Fact]
    public async Task Many_vehicles_without_vin_succeed()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        await using var db = As(t);
        db.AddRange(NewVehicle(t, null), NewVehicle(t, null), NewVehicle(t, null));
        await db.SaveChangesAsync();
        Assert.Equal(3, await db.Set<Vehicle>().CountAsync(v => v.Vin == null));
    }

    [Fact]
    public async Task Vehicle_cannot_be_active_stock_twice()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var vehicleId = await AddVehicleAsync(t);
        await using (var db = As(t))
        {
            db.Add(NewUnit(t, rooftop, vehicleId));
            await db.SaveChangesAsync();
        }

        await using var second = As(t);
        second.Add(NewUnit(t, rooftop, vehicleId, StockStatus.InTransit));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Sold_vehicle_can_be_restocked_as_trade()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var vehicleId = await AddVehicleAsync(t);
        await using (var db = As(t))
        {
            db.Add(NewUnit(t, rooftop, vehicleId, StockStatus.Sold));
            await db.SaveChangesAsync();
        }

        await using var restock = As(t);
        var unit = NewUnit(t, rooftop, vehicleId);
        unit.AcquisitionType = AcquisitionType.Trade;
        restock.Add(unit);
        await restock.SaveChangesAsync();

        Assert.True((await restock.Set<StockUnit>().SingleAsync(x => x.Id == unit.Id)).IsActiveStock);
    }

    [Fact]
    public async Task Transferred_unit_allows_new_unit_at_other_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var vehicleId = await AddVehicleAsync(t);
        Guid firstId;
        await using (var db = As(t))
        {
            var first = NewUnit(t, rooftopA, vehicleId);
            db.Add(first);
            await db.SaveChangesAsync();
            firstId = first.Id;
        }

        await using (var db = As(t))
        {
            var first = await db.Set<StockUnit>().SingleAsync(x => x.Id == firstId);
            first.Status = StockStatus.Transferred;
            db.Add(NewUnit(t, rooftopB, vehicleId, StockStatus.InTransit));
            await db.SaveChangesAsync();
        }

        await using var check = As(t);
        Assert.Equal(2, await check.Set<StockUnit>().CountAsync(x => x.VehicleId == vehicleId));
        Assert.False((await check.Set<StockUnit>().SingleAsync(x => x.Id == firstId)).IsActiveStock);
    }

    // Independent oracle: the statuses that close a unit. New enum values default to active and must be classified here on purpose.
    private static readonly HashSet<StockStatus> Closed =
        [StockStatus.Sold, StockStatus.Delivered, StockStatus.Wholesaled, StockStatus.Transferred, StockStatus.Voided];

    public static TheoryData<StockStatus, bool> AllStatuses()
    {
        var data = new TheoryData<StockStatus, bool>();
        foreach (var s in Enum.GetValues<StockStatus>())
            data.Add(s, !Closed.Contains(s));
        return data;
    }

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public async Task Unique_index_and_IsActiveStock_agree_for_every_status(StockStatus status, bool active)
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var vehicleId = await AddVehicleAsync(t);
        await using (var db = As(t))
        {
            var first = NewUnit(t, rooftop, vehicleId, status);
            db.Add(first);
            await db.SaveChangesAsync();
            Assert.Equal(active, (await db.Set<StockUnit>().SingleAsync(x => x.Id == first.Id)).IsActiveStock);
        }

        await using var second = As(t);
        second.Add(NewUnit(t, rooftop, vehicleId));
        if (active)
        {
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
            Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
        }
        else
        {
            await second.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Stock_number_is_unique_per_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var v1 = await AddVehicleAsync(t);
        var v2 = await AddVehicleAsync(t);
        var v3 = await AddVehicleAsync(t);
        await using (var db = As(t))
        {
            var u1 = NewUnit(t, rooftopA, v1);
            u1.StockNumber = "A100";
            var u3 = NewUnit(t, rooftopB, v3);
            u3.StockNumber = "A100"; // same number at another rooftop is fine
            db.AddRange(u1, u3);
            await db.SaveChangesAsync();
        }

        await using var dup = As(t);
        var u2 = NewUnit(t, rooftopA, v2);
        u2.StockNumber = "A100";
        dup.Add(u2);
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => dup.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Stock_unit_children_must_stay_at_the_units_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var vehicleId = await AddVehicleAsync(t);
        Guid unitId;
        await using (var db = As(t))
        {
            var u = NewUnit(t, rooftopA, vehicleId);
            db.Add(u);
            db.Add(new StockUnitPrice { TenantId = t, RooftopId = rooftopA, StockUnitId = u.Id, PriceType = PriceType.Retail, Amount = 25000m, EffectiveFrom = DateTime.UtcNow });
            await db.SaveChangesAsync();
            unitId = u.Id;
        }

        await using var wrong = As(t);
        wrong.Add(new StockUnitCost { TenantId = t, RooftopId = rooftopB, StockUnitId = unitId, CostType = CostType.Invoice, Amount = 20000m });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => wrong.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Feed_run_and_floor_plan_unit_must_stay_at_their_parents_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var vehicleId = await AddVehicleAsync(t);
        Guid feedId, lineId, unitId;
        await using (var db = As(t))
        {
            var feed = new InventoryFeed { TenantId = t, RooftopId = rooftopA, Name = "F" + Unique(), Destination = FeedDestination.CarsCom };
            var line = new FloorPlanLine { TenantId = t, RooftopId = rooftopA, LenderName = "Lender" };
            var unit = NewUnit(t, rooftopB, vehicleId);
            db.AddRange(feed, line, unit);
            await db.SaveChangesAsync();
            feedId = feed.Id; lineId = line.Id; unitId = unit.Id;
        }

        await using (var db = As(t))
        {
            db.Add(new InventoryFeedRun { TenantId = t, RooftopId = rooftopB, InventoryFeedId = feedId, StartedAt = DateTime.UtcNow, Status = FeedRunStatus.Running });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
        }

        await using (var db = As(t))
        {
            db.Add(new FloorPlanUnit { TenantId = t, RooftopId = rooftopB, FloorPlanLineId = lineId, StockUnitId = unitId, AmountFinanced = 1m, FinancedOn = new DateOnly(2026, 12, 1) });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
        }

        await using var ok = As(t);
        ok.Add(new InventoryFeedRun { TenantId = t, RooftopId = rooftopA, InventoryFeedId = feedId, StartedAt = DateTime.UtcNow, Status = FeedRunStatus.Running });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task Price_history_is_append_only_for_the_app()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Inv " + Unique());
        var vehicleId = await AddVehicleAsync(t);
        Guid unitId;
        await using (var db = As(t))
        {
            var u = NewUnit(t, rooftop, vehicleId);
            db.Add(u);
            await db.SaveChangesAsync();
            unitId = u.Id;
            db.Add(new StockUnitPrice { TenantId = t, RooftopId = rooftop, StockUnitId = unitId, PriceType = PriceType.Internet, Amount = 1m, EffectiveFrom = DateTime.UtcNow.AddDays(-1) });
            db.Add(new StockUnitPrice { TenantId = t, RooftopId = rooftop, StockUnitId = unitId, PriceType = PriceType.Internet, Amount = 2m, EffectiveFrom = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var current = await Db.ScalarAsync(conn,
            "SELECT TOP 1 Amount FROM inventory.StockUnitPrice WHERE StockUnitId = @u AND PriceType = N'Internet' ORDER BY EffectiveFrom DESC",
            ("@u", unitId));
        Assert.Equal(2m, current);

        var ex = await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE inventory.StockUnitPrice SET Amount = 9 WHERE StockUnitId = @u", ("@u", unitId)));
        Assert.True(Db.IsPermissionDenied(ex));
    }

    [Fact]
    public async Task Incentive_programs_are_read_only_for_the_app()
    {
        var id = Guid.NewGuid();
        await using (var admin = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString))
        {
            admin.Add(new IncentiveProgram
            {
                Id = id, Name = "Cash " + Unique(), Make = "Toyota", Region = "West",
                StartsOn = new DateOnly(2026, 12, 1), EndsOn = new DateOnly(2026, 12, 31), Amount = 1000m
            });
            await admin.SaveChangesAsync();
        }

        await using var db = As(Guid.NewGuid());
        Assert.True(await db.Set<IncentiveProgram>().AnyAsync(x => x.Id == id));
        db.Add(new IncentiveProgram
        {
            Name = "Nope", Make = "Honda", Region = "East",
            StartsOn = new DateOnly(2026, 12, 1), EndsOn = new DateOnly(2026, 12, 31), Amount = 1m
        });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(Db.IsPermissionDenied(Sql(e)));
    }

    [Fact]
    public async Task Customer_vehicle_must_reference_a_vehicle_in_the_same_tenant()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Inv A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Inv B " + Unique());
        var vehicleA = await AddVehicleAsync(a);

        await using var dbB = As(b);
        var customer = new Customer { TenantId = b, Type = CustomerType.Individual, FirstName = "Pat", LastName = "Lee", LifecycleStage = LifecycleStage.Prospect };
        dbB.Add(customer);
        await dbB.SaveChangesAsync();

        dbB.Add(new CustomerVehicle { TenantId = b, CustomerId = customer.Id, VehicleId = vehicleA, Relationship = VehicleRelationship.Owner });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => dbB.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);

        // And the same tenant's vehicle works.
        var vehicleB = await AddVehicleAsync(b);
        await using var ok = As(b);
        ok.Add(new CustomerVehicle { TenantId = b, CustomerId = customer.Id, VehicleId = vehicleB, Relationship = VehicleRelationship.Owner });
        await ok.SaveChangesAsync();
    }
}
