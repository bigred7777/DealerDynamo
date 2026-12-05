using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Fi;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Sales;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Sales;

[Collection("sql")]
public class SalesSchemaTests(SqlServerFixture sql)
{
    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static SqlException Sql(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    private async Task<Guid> AddRooftopAsync(Guid tenant)
    {
        await using var db = As(tenant);
        var r = new Rooftop { TenantId = tenant, Name = "Second " + Unique(), DealerCode = "D-" + Unique() };
        db.Add(r);
        await db.SaveChangesAsync();
        return r.Id;
    }

    private async Task<Guid> AddStockUnitAsync(Guid tenant, Guid rooftop)
    {
        await using var db = As(tenant);
        var v = new Vehicle { TenantId = tenant, Year = 2024, Make = "Toyota", Model = "Camry" };
        db.Add(v);
        await db.SaveChangesAsync();
        var u = new StockUnit
        {
            TenantId = tenant, RooftopId = rooftop, VehicleId = v.Id, StockNumber = "S" + Unique(),
            Condition = VehicleCondition.New, Status = StockStatus.Available, AcquiredAt = DateTime.UtcNow,
            AcquisitionType = AcquisitionType.Factory
        };
        db.Add(u);
        await db.SaveChangesAsync();
        return u.Id;
    }

    private async Task<Guid> AddUserAsync(Guid tenant)
    {
        await using var db = As(tenant);
        var u = new User { TenantId = tenant, Email = Unique() + "@example.com", DisplayName = "Rep", Status = UserStatus.Active };
        db.Add(u);
        await db.SaveChangesAsync();
        return u.Id;
    }

    private async Task<Guid> AddCustomerAsync(Guid tenant)
    {
        await using var db = As(tenant);
        var c = new Customer { TenantId = tenant, Type = CustomerType.Individual, FirstName = "Pat", LastName = "Buyer" };
        db.Add(c);
        await db.SaveChangesAsync();
        return c.Id;
    }

    private static Deal NewDeal(Guid tenant, Guid rooftop, string? number = null) =>
        new() { TenantId = tenant, RooftopId = rooftop, DealNumber = number ?? "D" + Unique(), Type = DealType.Retail, Status = DealStatus.Quote };

    private async Task<Guid> AddDealAsync(Guid tenant, Guid rooftop, string? number = null)
    {
        await using var db = As(tenant);
        var d = NewDeal(tenant, rooftop, number);
        db.Add(d);
        await db.SaveChangesAsync();
        return d.Id;
    }

    [Fact]
    public async Task Deal_update_writes_history_row()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var id = await AddDealAsync(t, rooftop);

        await using (var db = As(t))
        {
            var d = await db.Set<Deal>().SingleAsync(x => x.Id == id);
            d.Status = DealStatus.Pending;
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var versions = await read.Set<Deal>().TemporalAll().Where(x => x.Id == id).OrderBy(x => EF.Property<DateTime>(x, "PeriodStart")).ToListAsync();
        Assert.Equal(2, versions.Count);
        Assert.Equal([DealStatus.Quote, DealStatus.Pending], versions.Select(v => v.Status).ToArray());
    }

    [Fact]
    public async Task Deal_history_for_system_time_all_hides_other_tenant()
    {
        var (a, ra) = await TestData.SeedTenantAsync(sql, "Sales A " + Unique());
        var (b, rb) = await TestData.SeedTenantAsync(sql, "Sales B " + Unique());
        var idA = await AddDealAsync(a, ra);
        var idB = await AddDealAsync(b, rb);
        foreach (var (tenant, id) in new[] { (a, idA), (b, idB) })
        {
            await using var db = As(tenant);
            (await db.Set<Deal>().SingleAsync(x => x.Id == id)).Status = DealStatus.Pending;
            await db.SaveChangesAsync();
        }

        await using var scopeA = As(a);
        var seen = await scopeA.Set<Deal>().TemporalAll().ToListAsync();
        Assert.NotEmpty(seen);
        Assert.All(seen, d => Assert.Equal(a, d.TenantId));
        Assert.DoesNotContain(seen, d => d.Id == idB);
    }

    [Fact]
    public async Task Adding_column_to_deal_under_policy_succeeds()
    {
        // Admin DDL with the schema-bound policy and system versioning both on.
        await Db.ExecAsync(sql.AdminConnectionString, "ALTER TABLE sales.Deal ADD Tmp INT NULL;");
        try
        {
            Assert.Equal(1, await Db.ScalarAsync(sql.AdminConnectionString,
                "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('sales.DealHistory') AND name = 'Tmp'"));
        }
        finally
        {
            await Db.ExecAsync(sql.AdminConnectionString, "ALTER TABLE sales.Deal DROP COLUMN Tmp;");
        }
    }

    [Fact]
    public async Task Deal_cannot_sell_other_rooftops_stock()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var stockAtB = await AddStockUnitAsync(t, rooftopB);
        var dealId = await AddDealAsync(t, rooftopA);

        await using var db = As(t);
        db.Add(new DealVehicle { TenantId = t, RooftopId = rooftopA, DealId = dealId, StockUnitId = stockAtB, SellingPrice = 30000m });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Deal_can_sell_own_rooftops_stock()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var stock = await AddStockUnitAsync(t, rooftop);
        var dealId = await AddDealAsync(t, rooftop);

        await using var db = As(t);
        db.Add(new DealVehicle { TenantId = t, RooftopId = rooftop, DealId = dealId, StockUnitId = stock, SellingPrice = 30000m });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Deal_children_must_stay_at_the_deals_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var dealId = await AddDealAsync(t, rooftopA);
        var customer = await AddCustomerAsync(t);

        await using var db = As(t);
        db.Add(new DealBuyer { TenantId = t, RooftopId = rooftopB, DealId = dealId, CustomerId = customer, Role = BuyerRole.Buyer });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Opportunity_cannot_point_at_other_rooftops_deal()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var dealAtB = await AddDealAsync(t, rooftopB);
        var customer = await AddCustomerAsync(t);

        await using var db = As(t);
        db.Add(new Opportunity { TenantId = t, RooftopId = rooftopA, CustomerId = customer, Stage = OpportunityStage.New, DealId = dealAtB });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Delivered_before_funded_is_allowed()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var id = await AddDealAsync(t, rooftop);

        await using (var db = As(t))
        {
            var d = await db.Set<Deal>().SingleAsync(x => x.Id == id);
            d.Status = DealStatus.Contracted;
            d.ContractedAt = DateTime.UtcNow.AddDays(-3);
            d.DeliveredAt = DateTime.UtcNow.AddDays(-2); // spot delivery
            await db.SaveChangesAsync();
        }

        await using var read = As(t);
        var saved = await read.Set<Deal>().SingleAsync(x => x.Id == id);
        Assert.NotNull(saved.DeliveredAt);
        Assert.Null(saved.FundedAt);
    }

    [Fact]
    public async Task Deal_number_unique_per_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        await AddDealAsync(t, rooftopA, "1001");
        await AddDealAsync(t, rooftopB, "1001"); // same number at another rooftop is fine

        await using var db = As(t);
        db.Add(NewDeal(t, rooftopA, "1001"));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Second_vehicle_on_deal_throws()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var s1 = await AddStockUnitAsync(t, rooftop);
        var s2 = await AddStockUnitAsync(t, rooftop);
        var dealId = await AddDealAsync(t, rooftop);
        await using (var db = As(t))
        {
            db.Add(new DealVehicle { TenantId = t, RooftopId = rooftop, DealId = dealId, StockUnitId = s1, SellingPrice = 1m });
            await db.SaveChangesAsync();
        }

        await using var second = As(t);
        second.Add(new DealVehicle { TenantId = t, RooftopId = rooftop, DealId = dealId, StockUnitId = s2, SellingPrice = 1m });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Split_percent_above_one_violates_check()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var dealId = await AddDealAsync(t, rooftop);
        var user = await AddUserAsync(t);

        await using var db = As(t);
        db.Add(new DealSalesperson { TenantId = t, RooftopId = rooftop, DealId = dealId, UserId = user, SplitPercent = 1.5m });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
        Assert.Contains("CK_DealSalesperson_SplitPercent", Sql(e).Message);
    }

    [Fact]
    public async Task Split_percent_of_one_or_zero_is_allowed()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var dealId = await AddDealAsync(t, rooftop);
        var u1 = await AddUserAsync(t);
        var u2 = await AddUserAsync(t);

        await using var db = As(t);
        db.Add(new DealSalesperson { TenantId = t, RooftopId = rooftop, DealId = dealId, UserId = u1, SplitPercent = 1m });
        db.Add(new DealSalesperson { TenantId = t, RooftopId = rooftop, DealId = dealId, UserId = u2, SplitPercent = 0m });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Credit_application_requires_consent_timestamp()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var dealId = await AddDealAsync(t, rooftop);
        var customer = await AddCustomerAsync(t);

        // ConsentAt is a non-nullable CLR DateTime, so only raw SQL can send NULL.
        const string insert = """
            INSERT fi.CreditApplication (Id, TenantId, RooftopId, DealId, CustomerId, EncryptionKeyId, ConsentAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @r, @d, @c, N'key-1', @consent, SYSUTCDATETIME(), SYSUTCDATETIME());
            """;
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var args = (object consent) => new (string, object)[]
            { ("@t", t), ("@r", rooftop), ("@d", dealId), ("@c", customer), ("@consent", consent) };

        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, insert, args(DBNull.Value)));
        Assert.Equal(515, e.Number); // cannot insert NULL

        Assert.Equal(1, await Db.ExecAsync(conn, insert, args(DateTime.UtcNow)));
    }

    [Fact]
    public async Task Menu_presentation_json_must_be_valid()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var dealId = await AddDealAsync(t, rooftop);
        Guid menuId;
        await using (var db = As(t))
        {
            var m = new Menu { TenantId = t, RooftopId = rooftop, Name = "Standard" };
            db.Add(m);
            await db.SaveChangesAsync();
            menuId = m.Id;
        }

        await using var bad = As(t);
        bad.Add(new MenuPresentation
        {
            TenantId = t, RooftopId = rooftop, DealId = dealId, MenuId = menuId, PresentedAt = DateTime.UtcNow,
            OfferedJson = "not json", SelectedJson = "[]", DeclinedJson = "[]"
        });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => bad.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Tax_rules_are_global_and_read_only_for_the_app()
    {
        var jurisdiction = new TaxJurisdiction { Name = "State " + Unique(), Level = TaxJurisdictionLevel.State, Code = "TX" };
        await using (var admin = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString))
        {
            admin.Add(jurisdiction);
            admin.Add(new TaxRule { TaxJurisdictionId = jurisdiction.Id, Rate = 0.0625m, EffectiveFrom = new DateOnly(2020, 1, 1) });
            await admin.SaveChangesAsync();
        }

        var (t, _) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        await using var db = As(t);
        Assert.Single(await db.Set<TaxRule>().Where(r => r.TaxJurisdictionId == jurisdiction.Id).ToListAsync());

        db.Add(new TaxRule { TaxJurisdictionId = jurisdiction.Id, Rate = 0.1m, EffectiveFrom = new DateOnly(2021, 1, 1) });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.True(Db.IsPermissionDenied(Sql(e)));
    }

    [Theory]
    [InlineData("INSERT sales.DealHistory (Id) VALUES (NEWID())", 13559)]
    [InlineData("UPDATE sales.DealHistory SET DealNumber = N'x'", 13561)]
    [InlineData("DELETE sales.DealHistory", 13560)]
    public async Task App_cannot_write_deal_history(string statement, int engineError)
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, statement));
        // The app holds only SELECT, and the engine itself refuses writes to a history table (13559 insert, 13560 delete, 13561 update).
        Assert.Contains(e.Number, new[] { 229, engineError });
    }

    [Fact]
    public async Task Credit_application_without_a_deal_succeeds()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Sales " + Unique());
        var customer = await AddCustomerAsync(t);

        await using var db = As(t);
        db.Add(new CreditApplication { TenantId = t, RooftopId = rooftop, CustomerId = customer, EncryptionKeyId = "key-1", ConsentAt = DateTime.UtcNow });
        db.Add(new ComplianceCheck { TenantId = t, RooftopId = rooftop, CustomerId = customer, CheckType = ComplianceCheckType.Ofac, Result = ComplianceResult.Pass, CheckedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    public static TheoryData<string> CreditRecordKinds => ["CreditApplication", "CreditReport", "ComplianceCheck"];

    private static object NewCreditRecord(string kind, Guid tenant, Guid rooftop, Guid customer) => kind switch
    {
        "CreditApplication" => new CreditApplication { TenantId = tenant, RooftopId = rooftop, CustomerId = customer, EncryptionKeyId = "key-1", ConsentAt = DateTime.UtcNow },
        "CreditReport" => new CreditReport { TenantId = tenant, RooftopId = rooftop, CustomerId = customer, Bureau = "Equifax", PulledAt = DateTime.UtcNow, PermissiblePurpose = "Credit transaction", EncryptionKeyId = "key-1" },
        _ => new ComplianceCheck { TenantId = tenant, RooftopId = rooftop, CustomerId = customer, CheckType = ComplianceCheckType.Ofac, Result = ComplianceResult.Pass, CheckedAt = DateTime.UtcNow },
    };

    // With DealId NULL nothing else ties the row to a rooftop: the composite (TenantId, RooftopId) FK to platform.Rooftop must.
    [Theory]
    [MemberData(nameof(CreditRecordKinds))]
    public async Task Credit_record_without_deal_rejects_unknown_or_other_tenants_rooftop(string kind)
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Fi " + Unique());
        var (_, otherTenantsRooftop) = await TestData.SeedTenantAsync(sql, "Fi other " + Unique());
        var customer = await AddCustomerAsync(t);

        foreach (var badRooftop in new[] { Guid.NewGuid(), otherTenantsRooftop })
        {
            await using var db = As(t);
            db.Add(NewCreditRecord(kind, t, badRooftop, customer));
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Equal(547, Sql(e).Number);
            Assert.Contains($"FK_{kind}_Rooftop_TenantId_RooftopId", Sql(e).Message);
        }

        await using var ok = As(t);
        ok.Add(NewCreditRecord(kind, t, rooftop, customer));
        await ok.SaveChangesAsync();
    }
}
