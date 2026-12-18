using DealerPlatform.Data;
using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Inventory;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Web;
using DealerPlatform.Security.People;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Migrator;

/// <summary>
/// Development data: the "Demo Auto Group" tenant with two rooftops on one accounting company, a user per role, a chart of
/// accounts, an open fiscal period, a posted journal entry, 20 vehicles in stock, 10 customers and a site.
/// Run it after <see cref="DatabaseMigrator"/> (the reference data comes from a migration). Idempotent: if the demo tenant
/// exists nothing is written, and everything is written in one transaction so a failed run leaves nothing behind.
/// RLS applies to the admin login too, so every write runs with the demo tenant in SESSION_CONTEXT.
/// People data encryption: the demo people are written encrypted, with their fingerprints (no plain copy since Task 7), through
/// <paramref name="people"/>; the demo dealership's data key and fingerprint key are created on their own connections and stay if the seed
/// fails (its id is fixed, so the next run uses them).
/// </summary>
public static class DevSeed
{
    public static readonly Guid DemoTenantId = new("d3e0a000-0000-4000-8000-000000000001");

    public const string TenantName = "Demo Auto Group";

    private sealed record DemoTenant(Guid? TenantId, Guid? UserId) : ITenantContext;

    public static async Task RunAsync(string adminConnectionString, MigratorPeople people, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(people);
        var options = new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(adminConnectionString).Options;
        await using var db = new PlatformDbContext(options, new DemoTenant(DemoTenantId, null));

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Set<Tenant>().AnyAsync(t => t.Id == DemoTenantId, ct))
            return;

        var t = DemoTenantId;
        db.Add(new Tenant { Id = t, Name = TenantName, Status = TenantStatus.Active });
        await db.SaveChangesAsync(ct);

        // Roles come from the global templates.
        await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles", ct);

        var company = new AccountingCompany
        {
            TenantId = t, Name = "Demo Auto Group LLC", LegalName = "Demo Auto Group LLC", DealerNumber = "DEMO-1",
            FiscalYearStartMonth = 1, BaseCurrency = "USD",
        };
        db.Add(company);
        await db.SaveChangesAsync(ct);

        var north = new Rooftop { TenantId = t, Name = "Demo Auto North", DealerCode = "DEMO-N", AccountingCompanyId = company.Id };
        var south = new Rooftop { TenantId = t, Name = "Demo Auto South", DealerCode = "DEMO-S", AccountingCompanyId = company.Id };
        db.AddRange(north, south);
        await db.SaveChangesAsync(ct);

        await SeedUsersAsync(db, people.Writer, t, north, south, ct);
        var ledger = await SeedLedgerAsync(db, t, company, ct);
        await SeedInventoryAsync(db, t, north, south, ct);
        await SeedCustomersAsync(db, t, north, ct);
        await SeedSiteAsync(db, t, north, south, ct);

        await db.PostJournalEntryAsync(new PostJournalEntryRequest(
            company.Id, ledger.Source, "Opening", null, DateOnly.FromDateTime(DateTime.UtcNow), "Opening capital contribution",
            [
                new JournalLineRequest(ledger.Cash, 250_000m, 0m, Memo: "Cash in bank"),
                new JournalLineRequest(ledger.Equity, 0m, 250_000m, Memo: "Owner's capital"),
            ]), ct);
        await db.PostJournalEntryAsync(new PostJournalEntryRequest(
            company.Id, ledger.Source, "Opening", null, DateOnly.FromDateTime(DateTime.UtcNow), "Opening parts stock",
            [
                new JournalLineRequest(ledger.PartsInventory, 12_345.67m, 0m),
                new JournalLineRequest(ledger.Cash, 0m, 12_345.67m),
            ]), ct);

        await tx.CommitAsync(ct);
    }

    private static async Task SeedUsersAsync(PlatformDbContext db, PeopleWriter writer, Guid t, Rooftop north, Rooftop south, CancellationToken ct)
    {
        var roles = await db.Set<Role>().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, ct);
        foreach (var template in ReferenceData.RoleTemplates)
        {
            var user = await writer.NewAsync(t, template.Code.ToLowerInvariant() + "@demo.example.test", "Demo " + template.Name, UserStatus.Active, ct);
            db.Add(user);
            await db.SaveChangesAsync(ct);
            db.Add(new UserRooftopRole { TenantId = t, UserId = user.Id, RooftopId = north.Id, RoleId = roles[template.Code].Id });
            if (template.Code is "GeneralManager" or "GroupAdmin")
                db.Add(new UserRooftopRole { TenantId = t, UserId = user.Id, RooftopId = south.Id, RoleId = roles[template.Code].Id });
        }

        await db.SaveChangesAsync(ct);
    }

    private sealed record Ledger(Guid Source, Guid Cash, Guid Equity, Guid PartsInventory);

    private static async Task<Ledger> SeedLedgerAsync(PlatformDbContext db, Guid t, AccountingCompany company, CancellationToken ct)
    {
        (string Number, string Name, AccountType Type, ControlType Control)[] chart =
        [
            ("1000", "Cash in bank", AccountType.Asset, ControlType.None),
            ("1200", "Customer receivables", AccountType.Asset, ControlType.Customer),
            ("1300", "New vehicle inventory", AccountType.Asset, ControlType.StockUnit),
            ("1310", "Used vehicle inventory", AccountType.Asset, ControlType.StockUnit),
            ("1400", "Parts inventory", AccountType.Asset, ControlType.None),
            ("2000", "Accounts payable", AccountType.Liability, ControlType.Vendor),
            ("2100", "Floor plan payable", AccountType.Liability, ControlType.None),
            ("3000", "Owner's capital", AccountType.Equity, ControlType.None),
            ("4000", "New vehicle sales", AccountType.Income, ControlType.None),
            ("4100", "Used vehicle sales", AccountType.Income, ControlType.None),
            ("4500", "Service labor sales", AccountType.Income, ControlType.None),
            ("4600", "Parts sales", AccountType.Income, ControlType.None),
            ("5000", "Cost of vehicle sales", AccountType.CostOfSales, ControlType.None),
            ("5500", "Cost of parts sold", AccountType.CostOfSales, ControlType.None),
            ("6000", "Salaries and wages", AccountType.Expense, ControlType.None),
        ];
        var accounts = chart.Select(a => new Account
        {
            TenantId = t, AccountingCompanyId = company.Id, Number = a.Number, Name = a.Name, Type = a.Type, ControlType = a.Control,
        }).ToList();
        db.AddRange(accounts);

        var today = DateTime.UtcNow;
        var start = new DateOnly(today.Year, today.Month, 1);
        db.Add(new FiscalPeriod
        {
            TenantId = t, AccountingCompanyId = company.Id, Year = today.Year, Period = today.Month,
            StartDate = start, EndDate = start.AddMonths(1).AddDays(-1), Status = FiscalPeriodStatus.Open,
        });
        var source = new JournalSource { TenantId = t, Code = "GJ", Name = "General journal" };
        db.Add(source);
        db.Add(new NumberSequence
        {
            TenantId = t, ScopeType = SequenceScope.AccountingCompany, ScopeId = company.Id, Kind = SequenceKind.JournalEntry, NextValue = 1,
        });
        await db.SaveChangesAsync(ct);

        Guid Of(string number) => accounts.Single(a => a.Number == number).Id;
        return new Ledger(source.Id, Of("1000"), Of("3000"), Of("1400"));
    }

    private static async Task SeedInventoryAsync(PlatformDbContext db, Guid t, Rooftop north, Rooftop south, CancellationToken ct)
    {
        (string Make, string Model)[] models =
            [("Toyota", "Camry"), ("Honda", "Civic"), ("Ford", "F-150"), ("Chevrolet", "Equinox"), ("Subaru", "Outback")];
        for (var i = 0; i < 20; i++)
        {
            var (make, model) = models[i % models.Length];
            var vehicle = new Vehicle
            {
                TenantId = t, Vin = $"DEMO{i + 1:D13}", Year = 2022 + i % 4, Make = make, Model = model, Trim = i % 2 == 0 ? "LE" : "XLE",
                Msrp = 24_000m + i * 750m,
            };
            db.Add(vehicle);
            await db.SaveChangesAsync(ct);
            db.Add(new StockUnit
            {
                TenantId = t, RooftopId = i % 2 == 0 ? north.Id : south.Id, VehicleId = vehicle.Id, StockNumber = $"S{1001 + i}",
                Condition = i < 10 ? VehicleCondition.New : VehicleCondition.Used, Status = StockStatus.Available,
                AcquiredAt = DateTime.UtcNow.AddDays(-i), AcquisitionType = i < 10 ? AcquisitionType.Factory : AcquisitionType.Auction,
                Odometer = i < 10 ? 10 : 20_000 + i * 1_000,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    private static async Task SeedCustomersAsync(PlatformDbContext db, Guid t, Rooftop rooftop, CancellationToken ct)
    {
        string[] first = ["Ava", "Liam", "Maya", "Noah", "Zoe", "Ethan", "Ivy", "Lucas", "Nora", "Owen"];
        string[] last = ["Adams", "Baker", "Chen", "Diaz", "Evans", "Foster", "Garcia", "Hughes", "Iyer", "Jones"];
        for (var i = 0; i < 10; i++)
            db.Add(new Customer
            {
                TenantId = t, Type = CustomerType.Individual, FirstName = first[i], LastName = last[i], PrimaryRooftopId = rooftop.Id,
                LifecycleStage = i < 7 ? LifecycleStage.Prospect : LifecycleStage.Customer, Source = "Dev seed",
            });
        await db.SaveChangesAsync(ct);
    }

    private static async Task SeedSiteAsync(PlatformDbContext db, Guid t, Rooftop north, Rooftop south, CancellationToken ct)
    {
        var site = new Site
        {
            TenantId = t, RooftopId = null, Name = "Demo Auto Group", Status = SiteStatus.Published, ThemeId = ReferenceData.DefaultThemeId,
            DefaultLocale = "en-US",
        };
        db.Add(site);
        await db.SaveChangesAsync(ct);
        var domain = new SiteDomain
        {
            TenantId = t, SiteId = site.Id, Hostname = "demo-auto-group.example.test", IsPrimary = true, TlsStatus = TlsStatus.Issued,
        };
        db.AddRange(
            new SiteRooftop { TenantId = t, SiteId = site.Id, RooftopId = north.Id },
            new SiteRooftop { TenantId = t, SiteId = site.Id, RooftopId = south.Id },
            domain);
        await db.SaveChangesAsync(ct);
        // Verification is privileged (ruling R14): domains are inserted unverified and verified by the platform procedure.
        await db.Database.ExecuteSqlAsync($"EXEC web.usp_VerifySiteDomain @SiteDomainId = {domain.Id}", ct);
    }
}
