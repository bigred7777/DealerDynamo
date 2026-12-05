using DealerPlatform.Data.Parts;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Service;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Parts;

[Collection("sql")]
public class PartsSchemaTests(SqlServerFixture sql)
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

    /// <summary>Manufacturer is a global reference table the app only reads, so it is seeded on the admin connection.</summary>
    private async Task<Guid> AddManufacturerAsync()
    {
        await using var db = TenantScope.Create(sql, Guid.NewGuid(), connectionString: sql.AdminConnectionString);
        var m = new Manufacturer { Code = "M" + Unique(), Name = "Honda " + Unique() };
        db.Add(m);
        await db.SaveChangesAsync();
        return m.Id;
    }

    private async Task<Guid> AddRooftopAsync(Guid tenant)
        => (await AddAsync(tenant, new Rooftop { TenantId = tenant, Name = "Second " + Unique(), DealerCode = "D-" + Unique() })).Id;

    private async Task<Guid> AddPartAsync(Guid tenant, Guid rooftop, Guid manufacturer, string? number = null)
        => (await AddAsync(tenant, new Part
        {
            TenantId = tenant, RooftopId = rooftop, ManufacturerId = manufacturer, PartNumber = number ?? "P" + Unique(),
            Description = "Oil filter", Cost = 4m, List = 9m, StockingStatus = StockingStatus.Stocked
        })).Id;

    private static PartTransaction Txn(Guid tenant, Guid rooftop, Guid part, PartTransactionKind kind, decimal qty, decimal cost = 4m)
        => new() { TenantId = tenant, RooftopId = rooftop, PartId = part, Kind = kind, Quantity = qty, UnitCost = cost, OccurredAt = DateTime.UtcNow };

    private async Task<PartStock> StockAsync(Guid tenant, Guid part)
    {
        await using var db = As(tenant);
        return await db.Set<PartStock>().SingleAsync(s => s.PartId == part);
    }

    [Fact]
    public async Task Part_number_unique_per_rooftop_and_manufacturer()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var honda = await AddManufacturerAsync();
        var ford = await AddManufacturerAsync();
        await AddPartAsync(t, rooftopA, honda, "15400-PLM");
        await AddPartAsync(t, rooftopB, honda, "15400-PLM"); // another rooftop
        await AddPartAsync(t, rooftopA, ford, "15400-PLM");  // another manufacturer

        await using var db = As(t);
        db.Add(new Part { TenantId = t, RooftopId = rooftopA, ManufacturerId = honda, PartNumber = "15400-PLM", Description = "dup", StockingStatus = StockingStatus.Stocked });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Catalog_part_number_unique_per_manufacturer()
    {
        var honda = await AddManufacturerAsync();
        await using (var db = TenantScope.Create(sql, Guid.NewGuid(), connectionString: sql.AdminConnectionString))
        {
            db.Add(new PartCatalog { ManufacturerId = honda, PartNumber = "X1", Description = "a", ListPrice = 1, Cost = 1 });
            await db.SaveChangesAsync();
        }

        await using var db2 = TenantScope.Create(sql, Guid.NewGuid(), connectionString: sql.AdminConnectionString);
        db2.Add(new PartCatalog { ManufacturerId = honda, PartNumber = "X1", Description = "b", ListPrice = 1, Cost = 1 });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    [Fact]
    public async Task Sale_before_receipt_drives_on_hand_negative()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());

        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Sale, -2));
        var stock = await StockAsync(t, part);
        Assert.Equal(-2m, stock.OnHand);
        Assert.NotNull(stock.LastSaleAt);

        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Receive, 5));
        Assert.Equal(3m, (await StockAsync(t, part)).OnHand);
    }

    [Fact]
    public async Task Transaction_insert_updates_on_hand()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());

        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Receive, 5));
        var afterReceive = await StockAsync(t, part);
        Assert.Equal(5m, afterReceive.OnHand);
        Assert.Null(afterReceive.LastSaleAt); // a receipt is not a sale

        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Sale, -2));
        var stock = await StockAsync(t, part);
        Assert.Equal(3m, stock.OnHand);
        Assert.NotNull(stock.LastSaleAt);
    }

    [Fact]
    public async Task Multi_row_insert_applies_every_row_including_repeats_for_one_part()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var m = await AddManufacturerAsync();
        var p1 = await AddPartAsync(t, rooftop, m);
        var p2 = await AddPartAsync(t, rooftop, m);
        var p3 = await AddPartAsync(t, rooftop, m);
        await AddAsync(t, Txn(t, rooftop, p3, PartTransactionKind.Receive, 10)); // p3 already has a stock row

        await using (var db = As(t))
        {
            db.AddRange(
                Txn(t, rooftop, p1, PartTransactionKind.Receive, 10),
                Txn(t, rooftop, p1, PartTransactionKind.Sale, -3),
                Txn(t, rooftop, p1, PartTransactionKind.Adjustment, -1),
                Txn(t, rooftop, p2, PartTransactionKind.Receive, 4),
                Txn(t, rooftop, p3, PartTransactionKind.RoIssue, -2),
                Txn(t, rooftop, p3, PartTransactionKind.Return, 1));
            await db.SaveChangesAsync();
        }

        Assert.Equal(6m, (await StockAsync(t, p1)).OnHand);
        Assert.Equal(4m, (await StockAsync(t, p2)).OnHand);
        var s3 = await StockAsync(t, p3);
        Assert.Equal(9m, s3.OnHand);
        Assert.NotNull(s3.LastSaleAt);

        await using var check = As(t);
        Assert.Equal(3, await check.Set<PartStock>().CountAsync(s => s.PartId == p1 || s.PartId == p2 || s.PartId == p3)); // one row each
    }

    [Fact]
    public async Task Updating_part_transaction_throws()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());
        var txn = await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Receive, 5));

        // The app login has no UPDATE/DELETE at all.
        await using (var conn = await Db.OpenAsync(sql.AppConnectionString, t))
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE parts.PartTransaction SET Quantity = 99 WHERE Id = @id", ("@id", txn.Id)));
            Assert.True(Db.IsPermissionDenied(e));
        }

        // Even the admin login is stopped by the trigger.
        var upd = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(sql.AdminConnectionString, "UPDATE parts.PartTransaction SET Quantity = 99 WHERE Id = @id", ("@id", txn.Id)));
        Assert.Contains("append-only", upd.Message);
        var del = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(sql.AdminConnectionString, "DELETE parts.PartTransaction WHERE Id = @id", ("@id", txn.Id)));
        Assert.Contains("append-only", del.Message);
        Assert.Equal(5m, (await StockAsync(t, part)).OnHand);
    }

    [Fact]
    public async Task App_cannot_update_on_hand_directly_but_can_update_min_max_reserved()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());
        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Receive, 5));

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE parts.PartStock SET OnHand = 100 WHERE PartId = @p", ("@p", part)));
        Assert.True(Db.IsPermissionDenied(e));

        Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE parts.PartStock SET Min = 2, Max = 8, Reserved = 1 WHERE PartId = @p", ("@p", part)));
        var s = await StockAsync(t, part);
        Assert.Equal((2m, 8m, 1m, 5m), (s.Min, s.Max, s.Reserved, s.OnHand));
    }

    [Fact]
    public async Task Negative_reserved_violates_check()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());
        await AddAsync(t, Txn(t, rooftop, part, PartTransactionKind.Receive, 5));

        await using var db = As(t);
        var stock = await db.Set<PartStock>().SingleAsync(s => s.PartId == part);
        stock.Reserved = -1;
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
        Assert.Contains("CK_PartStock_Reserved", Sql(e).Message);
    }

    [Fact]
    public async Task Transaction_cannot_reference_a_part_at_another_rooftop()
    {
        var (t, rooftopA) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var rooftopB = await AddRooftopAsync(t);
        var part = await AddPartAsync(t, rooftopA, await AddManufacturerAsync());

        await using var db = As(t);
        db.Add(Txn(t, rooftopB, part, PartTransactionKind.Receive, 1));
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
    }

    [Fact]
    public async Task Ro_part_requires_an_existing_part_at_the_same_rooftop()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        // A bogus PartId trips the new FK before any parent row matters, so the RO line can be missing too:
        // both FKs are 547, so assert on the constraint name.
        await using var db = As(t);
        db.Add(new ROPart { TenantId = t, RooftopId = rooftop, ROLineId = Guid.NewGuid(), PartId = Guid.NewGuid(), Qty = 1 });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(e).Number);
        Assert.Contains("FK_ROPart_Part_TenantId_RooftopId_PartId", Sql(e).Message);
    }

    [Fact]
    public async Task Ticket_and_purchase_order_numbers_unique_per_rooftop_and_lines_numbered_once()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var m = await AddManufacturerAsync();
        var part = await AddPartAsync(t, rooftop, m);
        var vendor = await AddAsync(t, new Vendor { TenantId = t, VendorNumber = "V1", Name = "Vendor" });
        var ticket = await AddAsync(t, new PartsTicket { TenantId = t, RooftopId = rooftop, TicketNumber = "T1", Kind = PartsTicketKind.Counter, Status = PartsTicketStatus.Open });
        var po = await AddAsync(t, new PurchaseOrder { TenantId = t, RooftopId = rooftop, PoNumber = "PO1", VendorId = vendor.Id, Kind = PurchaseOrderKind.Stock, Status = PurchaseOrderStatus.Draft });
        await AddAsync(t, new PartsTicketLine { TenantId = t, RooftopId = rooftop, PartsTicketId = ticket.Id, LineNumber = 1, PartId = part, Quantity = 1, UnitPrice = 9, UnitCost = 4 });
        await AddAsync(t, new PurchaseOrderLine { TenantId = t, RooftopId = rooftop, PurchaseOrderId = po.Id, LineNumber = 1, PartId = part, QtyOrdered = 5, UnitCost = 4 });

        await using (var db = As(t))
        {
            db.Add(new PartsTicket { TenantId = t, RooftopId = rooftop, TicketNumber = "T1", Kind = PartsTicketKind.Counter, Status = PartsTicketStatus.Open });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
        }

        await using (var db = As(t))
        {
            db.Add(new PartsTicketLine { TenantId = t, RooftopId = rooftop, PartsTicketId = ticket.Id, LineNumber = 1, PartId = part, Quantity = 1, UnitPrice = 9, UnitCost = 4 });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
        }

        await using (var db = As(t))
        {
            db.Add(new PurchaseOrder { TenantId = t, RooftopId = rooftop, PoNumber = "PO1", VendorId = vendor.Id, Kind = PurchaseOrderKind.Stock, Status = PurchaseOrderStatus.Draft });
            var e = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
            Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
        }
    }

    [Fact]
    public async Task Physical_count_variance_is_counted_minus_expected_and_unique_per_part()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var part = await AddPartAsync(t, rooftop, await AddManufacturerAsync());
        var inv = await AddAsync(t, new PhysicalInventory { TenantId = t, RooftopId = rooftop, Name = "Cycle 1", Kind = PhysicalInventoryKind.Cycle, Status = PhysicalInventoryStatus.Open, StartedAt = DateTime.UtcNow });
        var count = await AddAsync(t, new PhysicalCount { TenantId = t, RooftopId = rooftop, PhysicalInventoryId = inv.Id, PartId = part, ExpectedQty = 10, CountedQty = 8 });

        await using (var db = As(t))
            Assert.Equal(-2m, (await db.Set<PhysicalCount>().SingleAsync(c => c.Id == count.Id)).Variance);

        await using var db2 = As(t);
        db2.Add(new PhysicalCount { TenantId = t, RooftopId = rooftop, PhysicalInventoryId = inv.Id, PartId = part, ExpectedQty = 1, CountedQty = 1 });
        var e = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Contains(Sql(e).Number, new[] { 2601, 2627 });
    }

    private static readonly string InsertStock =
        "INSERT parts.PartStock (Id, TenantId, RooftopId, PartId, OnHand, OnOrder, Reserved, Min, Max, CreatedAt, UpdatedAt) " +
        "VALUES (NEWID(), @t, @r, @p, @oh, 0, 0, 0, 0, SYSUTCDATETIME(), SYSUTCDATETIME())";

    [Fact]
    public async Task App_cannot_insert_stock_row_with_nonzero_on_hand_but_can_with_zero()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var m = await AddManufacturerAsync();
        var bad = await AddPartAsync(t, rooftop, m);
        var ok = await AddPartAsync(t, rooftop, m);

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, InsertStock, ("@t", t), ("@r", rooftop), ("@p", bad), ("@oh", 5m)));
        Assert.Contains("OnHand", e.Message);
        Assert.Equal(1, await Db.ExecAsync(conn, InsertStock, ("@t", t), ("@r", rooftop), ("@p", ok), ("@oh", 0m)));
    }

    [Fact]
    public async Task App_cannot_update_stock_part_id_or_last_sale_at()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "Parts " + Unique());
        var m = await AddManufacturerAsync();
        var a = await AddPartAsync(t, rooftop, m);
        var b = await AddPartAsync(t, rooftop, m);
        await AddAsync(t, Txn(t, rooftop, a, PartTransactionKind.Receive, 50));

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var e1 = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE parts.PartStock SET PartId = @b WHERE PartId = @a", ("@a", a), ("@b", b)));
        Assert.True(Db.IsPermissionDenied(e1));
        var e2 = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE parts.PartStock SET LastSaleAt = SYSUTCDATETIME() WHERE PartId = @a", ("@a", a)));
        Assert.True(Db.IsPermissionDenied(e2));
    }
}
