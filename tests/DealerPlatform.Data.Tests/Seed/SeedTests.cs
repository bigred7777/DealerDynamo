using DealerPlatform.Data.Accounting;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Migrator;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Seed;

[Collection("sql")]
public class SeedTests(SqlServerFixture sql)
{
    private static readonly string[] TemplateCodes =
        ["Salesperson", "BdcAgent", "SalesManager", "FiManager", "ServiceAdvisor", "Technician", "PartsCounter", "Office", "GeneralManager", "GroupAdmin"];

    private static readonly string[] RequiredPermissions =
    [
        "customer.read", "customer.write", "customer.sensitive.read", "lead.assign", "deal.desk", "deal.book",
        "fi.credit.pull", "ro.write", "parts.sell", "gl.post", "gl.period.close", "tenant.admin",
    ];

    [Fact]
    public async Task Role_templates_and_permissions_exist()
    {
        await using var db = TenantScope.Create(sql, null);
        var templates = await db.Set<RoleTemplate>().ToListAsync();
        foreach (var code in TemplateCodes)
        {
            var t = Assert.Single(templates, x => x.Code == code);
            Assert.True(await db.Set<RoleTemplatePermission>().AnyAsync(p => p.RoleTemplateId == t.Id), code + " has no permissions");
        }

        // Other tests add their own permissions and templates to the shared database, so look only at the seeded ones.
        var seeded = ReferenceData.Permissions.Select(p => p.Code).ToList();
        var perms = await db.Set<Permission>().Where(p => seeded.Contains(p.Code)).Select(p => p.Code).ToListAsync();
        Assert.Equal(seeded.Count, perms.Count);
        Assert.All(RequiredPermissions, p => Assert.Contains(p, perms));
        Assert.All(seeded, p => Assert.Matches(@"^[a-z]+(\.[a-z]+)+$", p));

        var groupAdmin = templates.Single(x => x.Code == "GroupAdmin");
        var adminPerms = await db.Set<RoleTemplatePermission>().CountAsync(p => p.RoleTemplateId == groupAdmin.Id);
        Assert.Equal(perms.Count, adminPerms);
    }

    private async Task SeedAsync()
    {
        await using var people = TestPeople.Migrator(sql);
        await DevSeed.RunAsync(sql.AdminConnectionString, people);
    }

    [Fact]
    public async Task Seeded_people_are_stored_both_ways()
    {
        await SeedAsync();
        await using var db = TenantScope.Create(sql, DevSeed.DemoTenantId);
        var seeded = await db.Set<User>().AsNoTracking().Where(u => u.Email.EndsWith("@demo.example.test")).ToListAsync();
        Assert.Equal(TemplateCodes.Length, seeded.Count);
        var directory = TestPeople.Directory(sql);
        foreach (var user in seeded)
        {
            Assert.NotNull(user.EmailEncrypted);
            Assert.NotNull(user.DisplayNameEncrypted);
            Assert.False(string.IsNullOrEmpty(user.EncryptionKeyId));
            Assert.NotNull(user.EmailFingerprint);
            // Readable by a host on the same key (the API's), and what it reads is what the plain columns hold.
            var person = await directory.PersonOfAsync(db, user.Id, default);
            Assert.True(person is { Readable: true }, user.Id.ToString());
            Assert.Equal(user.Email, person.Email);
            Assert.Equal(user.DisplayName, person.DisplayName);
            Assert.Equal(user.EmailFingerprint, await TestPeople.Fingerprints(sql).OfAsync(DevSeed.DemoTenantId, user.Email, default));
        }
    }

    [Fact]
    public async Task Dev_seed_tenant_has_provisioned_roles()
    {
        await SeedAsync();
        await using var db = TenantScope.Create(sql, DevSeed.DemoTenantId);
        var roles = await db.Set<Role>().Select(r => r.TemplateCode).ToListAsync();
        Assert.All(TemplateCodes, c => Assert.Contains(c, roles));
        Assert.Equal(2, await db.Set<Rooftop>().CountAsync());
        Assert.Single(await db.Set<Rooftop>().Select(r => r.AccountingCompanyId).Distinct().ToListAsync());
        Assert.Equal(20, await db.Set<DealerPlatform.Data.Inventory.StockUnit>().CountAsync());
        Assert.Equal(10, await db.Set<DealerPlatform.Data.Crm.Customer>().CountAsync());
        Assert.Equal(1, await db.Set<DealerPlatform.Data.Web.Site>().CountAsync());
        Assert.True(await db.Set<User>().CountAsync() >= TemplateCodes.Length);
    }

    [Fact]
    public async Task Dev_seed_runs_twice_without_error()
    {
        await SeedAsync();
        await SeedAsync();
        await using var db = TenantScope.Create(sql, DevSeed.DemoTenantId);
        Assert.Equal(1, await db.Set<AccountingCompany>().CountAsync());
        Assert.Equal(2, await db.Set<Rooftop>().CountAsync());
        Assert.Equal(20, await db.Set<DealerPlatform.Data.Inventory.Vehicle>().CountAsync());
        Assert.Equal(2, await db.Set<JournalEntry>().CountAsync());
        Assert.Equal(TemplateCodes.Length, await db.Set<Role>().CountAsync(r => TemplateCodes.Contains(r.TemplateCode!)));
    }

    [Fact]
    public async Task Dev_seed_site_domain_is_verified_through_the_platform_procedure_and_routed()
    {
        await SeedAsync();
        var row = Assert.Single(await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT TenantId FROM web.HostnameRoute WHERE Hostname = N'demo-auto-group.example.test'"));
        Assert.Equal(DevSeed.DemoTenantId, row[0]);
    }

    [Fact]
    public async Task Dev_seed_trial_balance_is_zero()
    {
        await SeedAsync();
        await using var db = TenantScope.Create(sql, DevSeed.DemoTenantId);
        var balances = await db.Set<AccountBalance>().ToListAsync();
        Assert.NotEmpty(balances);
        Assert.Equal(balances.Sum(b => b.DebitTotal), balances.Sum(b => b.CreditTotal));
        Assert.True(balances.Sum(b => b.DebitTotal) > 0);
    }
}
