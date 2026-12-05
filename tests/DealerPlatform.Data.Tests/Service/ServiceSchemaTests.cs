using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Service;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Service;

[Collection("sql")]
public class ServiceSchemaTests(SqlServerFixture sql)
{
    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static SqlException Sql(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    private async Task<T> AddAsync<T>(Guid tenant, T entity) where T : class
    {
        await using var db = As(tenant);
        db.Add(entity);
        await db.SaveChangesAsync();
        return entity;
    }

    private async Task<Guid> AddRooftopAsync(Guid tenant)
        => (await AddAsync(tenant, new Rooftop { TenantId = tenant, Name = "Second " + Unique(), DealerCode = "D-" + Unique() })).Id;

    private async Task<Guid> AddCustomerAsync(Guid tenant)
        => (await AddAsync(tenant, new Customer { TenantId = tenant, Type = CustomerType.Individual, FirstName = "Pat", LastName = "Owner" })).Id;

    private async Task<Guid> AddVehicleAsync(Guid tenant)
        => (await AddAsync(tenant, new Vehicle { TenantId = tenant, Year = 2022, Make = "Honda", Model = "Civic" })).Id;

    private async Task<Guid> AddPayTypeAsync(Guid tenant, Guid rooftop, string code = "C")
        => (await AddAsync(tenant, new PayType { TenantId = tenant, RooftopId = rooftop, Code = code, Name = "Customer", Category = PayTypeCategory.Customer })).Id;

    private async Task<Guid> AddRoAsync(Guid tenant, Guid rooftop, string? number = null)
    {
        var customer = await AddCustomerAsync(tenant);
        var vehicle = await AddVehicleAsync(tenant);
        return (await AddAsync(tenant, new RepairOrder
        {
            TenantId = tenant, RooftopId = rooftop, RONumber = number ?? "R" + Unique(), CustomerId = customer, VehicleId = vehicle,
            OpenedAt = DateTime.UtcNow, Status = RoStatus.Open
        })).Id;
    }

    private async Task<Guid> AddLineAsync(Guid tenant, Guid rooftop, Guid ro, Guid payType, int number = 1, ROLineStatus status = ROLineStatus.Open)
        => (await AddAsync(tenant, new ROLine
        {
            TenantId = tenant, RooftopId = rooftop, RepairOrderId = ro, LineNumber = number, PayTypeId = payType, Status = status
        })).Id;

    private async Task<Guid> AddTechnicianAsync(Guid tenant, Guid rooftop)
    {
        var user = await AddAsync(tenant, new User { TenantId = tenant, Email = Unique() + "@example.com", DisplayName = "Tech", Status = UserStatus.Active });
        return (await AddAsync(tenant, new Technician { TenantId = tenant, RooftopId = rooftop, UserId = user.Id, PayPlan = PayPlan.FlatRate })).Id;
    }

    [Fact]
    public async Task Ro_number_unique_per_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        await AddRoAsync(t, rooftopA, "5001");
        await AddRoAsync(t, rooftopB, "5001"); // another rooftop may reuse the number

        var customer = await AddCustomerAsync(t);
        var vehicle = await AddVehicleAsync(t);
        await using var db = As(t);
        db.Add(new RepairOrder { TenantId = t, RooftopId = rooftopA, RONumber = "5001", CustomerId = customer, VehicleId = vehicle, OpenedAt = DateTime.UtcNow, Status = RoStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Duplicate_line_number_on_ro_throws()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var pay = await AddPayTypeAsync(t, rooftop);
        var ro = await AddRoAsync(t, rooftop);
        await AddLineAsync(t, rooftop, ro, pay, 1);

        await using var db = As(t);
        db.Add(new ROLine { TenantId = t, RooftopId = rooftop, RepairOrderId = ro, LineNumber = 1, PayTypeId = pay, Status = ROLineStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Clock_off_before_clock_on_violates_check()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var tech = await AddTechnicianAsync(t, rooftop);
        var ro = await AddRoAsync(t, rooftop);
        var on = DateTime.UtcNow;

        await using var db = As(t);
        db.Add(new TechTimePunch { TenantId = t, RooftopId = rooftop, TechnicianId = tech, RepairOrderId = ro, ClockOnAt = on, ClockOffAt = on.AddMinutes(-5) });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
        Assert.Contains("CK_TechTimePunch_ClockOff", Sql(e).Message);
    }

    [Fact]
    public async Task Open_punch_and_later_clock_off_are_allowed()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var tech = await AddTechnicianAsync(t, rooftop);
        var ro = await AddRoAsync(t, rooftop);
        var on = DateTime.UtcNow;

        await using var db = As(t);
        db.Add(new TechTimePunch { TenantId = t, RooftopId = rooftop, TechnicianId = tech, RepairOrderId = ro, ClockOnAt = on });
        db.Add(new TechTimePunch { TenantId = t, RooftopId = rooftop, TechnicianId = tech, RepairOrderId = ro, ClockOnAt = on, ClockOffAt = on.AddHours(1) });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Closed_ro_with_open_line_is_allowed_at_db_level()
    {
        // The "all lines complete before close" rule lives in the service layer (Plan 5); the database must not enforce it.
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var pay = await AddPayTypeAsync(t, rooftop);
        var ro = await AddRoAsync(t, rooftop);
        await AddLineAsync(t, rooftop, ro, pay, 1, ROLineStatus.Open);

        await using var db = As(t);
        var saved = await db.Set<RepairOrder>().SingleAsync(x => x.Id == ro);
        saved.Status = RoStatus.Closed;
        saved.ClosedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Negative_labor_hours_violate_check()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var pay = await AddPayTypeAsync(t, rooftop);
        var line = await AddLineAsync(t, rooftop, await AddRoAsync(t, rooftop), pay);

        foreach (var (actual, flag) in new[] { (-1m, 1m), (1m, -1m) })
        {
            await using var db = As(t);
            db.Add(new ROLabor { TenantId = t, RooftopId = rooftop, ROLineId = line, ActualHours = actual, FlagHours = flag, LaborRate = 100m, Amount = 100m });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
            Assert.Contains("CK_ROLabor_Hours", Sql(e).Message);
        }

        await using var ok = As(t);
        ok.Add(new ROLabor { TenantId = t, RooftopId = rooftop, ROLineId = line, ActualHours = 0m, FlagHours = 0m, LaborRate = 100m, Amount = 0m });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task Pay_type_code_unique_per_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        await AddPayTypeAsync(t, rooftopA, "W");
        await AddPayTypeAsync(t, rooftopB, "W");

        await using var db = As(t);
        db.Add(new PayType { TenantId = t, RooftopId = rooftopA, Code = "W", Name = "Warranty", Category = PayTypeCategory.Warranty });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Op_code_unique_per_rooftop()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        await AddAsync(t, new OpCode { TenantId = t, RooftopId = rooftop, Code = "OIL", Description = "Oil change", DefaultHours = 0.5m });

        await using var db = As(t);
        db.Add(new OpCode { TenantId = t, RooftopId = rooftop, Code = "OIL", Description = "Again", DefaultHours = 1m });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Ro_children_must_stay_at_the_ros_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var payB = await AddPayTypeAsync(t, rooftopB);
        var ro = await AddRoAsync(t, rooftopA);

        await using var db = As(t);
        db.Add(new ROLine { TenantId = t, RooftopId = rooftopB, RepairOrderId = ro, LineNumber = 1, PayTypeId = payB, Status = ROLineStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Ro_line_cannot_use_other_rooftops_pay_type_or_technician()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var payA = await AddPayTypeAsync(t, rooftopA);
        var payB = await AddPayTypeAsync(t, rooftopB);
        var techB = await AddTechnicianAsync(t, rooftopB);
        var ro = await AddRoAsync(t, rooftopA);

        await using (var db = As(t))
        {
            db.Add(new ROLine { TenantId = t, RooftopId = rooftopA, RepairOrderId = ro, LineNumber = 1, PayTypeId = payB, Status = ROLineStatus.Open });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
        }

        await using var db2 = As(t);
        db2.Add(new ROLine { TenantId = t, RooftopId = rooftopA, RepairOrderId = ro, LineNumber = 2, PayTypeId = payA, TechnicianId = techB, Status = ROLineStatus.Open });
        var e2 = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(547, Sql(e2).Number);
    }

    [Fact]
    public async Task Ro_cannot_reference_another_tenants_customer()
    {
        var (a, ra) = await TestData.SeedTenantAsync(sql, "Svc A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Svc B " + Unique());
        var customerB = await AddCustomerAsync(b);
        var vehicleA = await AddVehicleAsync(a);

        await using var db = As(a);
        db.Add(new RepairOrder { TenantId = a, RooftopId = ra, RONumber = "X1", CustomerId = customerB, VehicleId = vehicleA, OpenedAt = DateTime.UtcNow, Status = RoStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Recon_order_repair_order_must_be_at_the_same_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var roAtB = await AddRoAsync(t, rooftopB);
        var roAtA = await AddRoAsync(t, rooftopA);
        var vehicle = await AddVehicleAsync(t);
        var stock = (await AddAsync(t, new StockUnit
        {
            TenantId = t, RooftopId = rooftopA, VehicleId = vehicle, StockNumber = "S" + Unique(), Condition = VehicleCondition.Used,
            Status = StockStatus.Available, AcquiredAt = DateTime.UtcNow, AcquisitionType = AcquisitionType.Trade
        })).Id;

        await using (var db = As(t))
        {
            db.Add(new ReconOrder { TenantId = t, RooftopId = rooftopA, StockUnitId = stock, RepairOrderId = roAtB, Status = ReconStatus.Pending });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
        }

        await using var ok = As(t);
        ok.Add(new ReconOrder { TenantId = t, RooftopId = rooftopA, StockUnitId = stock, RepairOrderId = roAtA, Status = ReconStatus.Pending });
        await ok.SaveChangesAsync();
    }

    [Fact]
    public async Task Vehicle_recall_links_tenant_vehicle_to_global_recall_once()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Svc " + Unique());
        var vehicle = await AddVehicleAsync(t);
        var recall = new Recall { CampaignNumber = "24V-" + Unique(), Make = "Honda", Title = "Fuel pump" };
        await using (var admin = TenantScope.Create(sql, t, connectionString: sql.AdminConnectionString))
        {
            admin.Add(recall);
            await admin.SaveChangesAsync();
        }

        await AddAsync(t, new VehicleRecall { TenantId = t, VehicleId = vehicle, RecallId = recall.Id, Status = VehicleRecallStatus.Open });

        await using var db = As(t);
        db.Add(new VehicleRecall { TenantId = t, VehicleId = vehicle, RecallId = recall.Id, Status = VehicleRecallStatus.Open });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });

        // The app can read the global catalog but not write it.
        await using var app = As(t);
        Assert.Equal(1, await app.Set<Recall>().CountAsync(r => r.Id == recall.Id));
        app.Add(new Recall { CampaignNumber = "X" + Unique(), Make = "Honda", Title = "Nope" });
        var denied = await Assert.ThrowsAsync<DbUpdateException>(() => app.SaveChangesAsync());
        Assert.Equal(229, Sql(denied).Number);
    }
}
