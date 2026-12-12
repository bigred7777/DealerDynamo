using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Web;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Seed;

/// <summary>
/// Global reference rows (permissions, role templates, plans, themes), applied by the <c>ReferenceData</c> migration through
/// <c>HasData</c>. Ids are hard-coded so the model snapshot is stable. Tenants get their roles from these templates through
/// <c>platform.usp_ProvisionTenantRoles</c>; adding a template or permission later is a new migration.
/// </summary>
public static class ReferenceData
{
    private static readonly DateTime SeededAt = new(2026, 12, 5, 0, 0, 0, DateTimeKind.Utc);

    private static Guid Id(int kind, int n) => new($"{kind:x8}-5eed-4000-8000-{n:x12}");

    public static readonly IReadOnlyList<(string Code, string Description)> Permissions =
    [
        ("customer.read", "View customers and their contact points"),
        ("customer.write", "Create and edit customers"),
        ("customer.sensitive.read", "View sensitive customer data such as driver licence and date of birth"),
        ("lead.read", "View leads and opportunities"),
        ("lead.write", "Create and work leads and opportunities"),
        ("lead.assign", "Assign leads and manage the up queue"),
        ("appointment.write", "Schedule appointments"),
        ("inventory.read", "View inventory"),
        ("inventory.write", "Receive and edit inventory"),
        ("inventory.price", "Change inventory prices and costs"),
        ("deal.read", "View deals"),
        ("deal.write", "Write up deals"),
        ("deal.desk", "Desk deals: structure, payments and approvals"),
        ("deal.book", "Book and contract deals"),
        ("fi.read", "View finance and insurance data"),
        ("fi.credit.pull", "Pull customer credit"),
        ("fi.products.sell", "Sell finance and insurance products"),
        ("ro.read", "View repair orders"),
        ("ro.write", "Write and edit repair orders"),
        ("ro.close", "Close and invoice repair orders"),
        ("ro.technician", "Clock on and complete repair order lines"),
        ("parts.read", "View parts inventory"),
        ("parts.sell", "Sell parts over the counter"),
        ("parts.adjust", "Adjust parts stock and prices"),
        ("gl.read", "View the general ledger and statements"),
        ("gl.post", "Post journal entries"),
        ("gl.period.close", "Close and lock fiscal periods"),
        ("website.manage", "Manage the dealership website"),
        ("report.read", "View reports"),
        ("user.manage", "Manage users and roles"),
        ("tenant.admin", "Administer the tenant: settings, rooftops and subscriptions"),
        // Plan 3 (CRM). Appended, never inserted: ids are assigned by list position. Tenants onboarded before the CrmCustomers
        // migration got them through its backfill (Sql/008_crm_permissions_backfill.sql).
        ("crm.configure", "Configure lead sources, routing rules, sales processes and message templates"),
        ("campaign.manage", "Create and send marketing campaigns"),
        // Chat plan Task 1. Appended: GeneralManager and GroupAdmin get it through their templates below. Tenants onboarded before the
        // ChatThreads migration got it through its backfill (Sql/010_chat_support_backfill.sql).
        ("chat.support", "Chat with DealerDynamo support"),
    ];

    private static readonly string[] SalesFloor =
        ["customer.read", "customer.write", "lead.read", "lead.write", "appointment.write", "inventory.read", "deal.read", "deal.write"];

    private static readonly string[] SalesManagement =
    [
        .. SalesFloor, "customer.sensitive.read", "lead.assign", "inventory.write", "inventory.price", "deal.desk", "deal.book",
        "fi.read", "report.read", "crm.configure", "campaign.manage",
    ];

    public static readonly IReadOnlyList<(string Code, string Name, string[] Permissions)> RoleTemplates =
    [
        ("Salesperson", "Salesperson", SalesFloor),
        ("BdcAgent", "BDC Agent", ["customer.read", "customer.write", "lead.read", "lead.write", "appointment.write", "inventory.read"]),
        ("SalesManager", "Sales Manager", SalesManagement),
        ("FiManager", "F&I Manager",
            ["customer.read", "customer.sensitive.read", "deal.read", "deal.book", "fi.read", "fi.credit.pull", "fi.products.sell", "inventory.read"]),
        ("ServiceAdvisor", "Service Advisor",
            ["customer.read", "customer.write", "appointment.write", "ro.read", "ro.write", "ro.close", "parts.read", "inventory.read"]),
        ("Technician", "Technician", ["ro.read", "ro.technician", "parts.read"]),
        ("PartsCounter", "Parts Counter", ["customer.read", "parts.read", "parts.sell", "parts.adjust", "ro.read"]),
        ("Office", "Office",
            ["customer.read", "deal.read", "fi.read", "ro.read", "parts.read", "gl.read", "gl.post", "gl.period.close", "report.read"]),
        ("GeneralManager", "General Manager",
            [.. Permissions.Select(p => p.Code).Where(c => c != "tenant.admin")]),
        ("GroupAdmin", "Group Admin", [.. Permissions.Select(p => p.Code)]),
    ];

    public static readonly IReadOnlyList<(string Code, string Name, decimal MonthlyPrice)> Plans =
    [
        ("crm", "CRM", 499m),
        ("crm-web", "CRM + Websites", 899m),
        ("dms", "Full DMS", 2499m),
    ];

    public static readonly IReadOnlyList<(string Code, string Name)> Themes =
    [
        ("classic", "Classic"),
        ("modern", "Modern"),
    ];

    /// <summary>Id of the first seeded theme, for dev data.</summary>
    public static Guid DefaultThemeId => Id(4, 1);

    public static void Apply(ModelBuilder mb)
    {
        mb.Entity<Permission>().HasData(Permissions.Select((p, i) => new Permission
        {
            Id = Id(1, i + 1), Code = p.Code, Description = p.Description, CreatedAt = SeededAt, UpdatedAt = SeededAt,
        }));
        mb.Entity<RoleTemplate>().HasData(RoleTemplates.Select((t, i) => new RoleTemplate
        {
            Id = Id(2, i + 1), Code = t.Code, Name = t.Name, CreatedAt = SeededAt, UpdatedAt = SeededAt,
        }));

        var links = new List<RoleTemplatePermission>();
        for (var t = 0; t < RoleTemplates.Count; t++)
            foreach (var code in RoleTemplates[t].Permissions)
            {
                var p = Permissions.ToList().FindIndex(x => x.Code == code);
                if (p < 0) throw new InvalidOperationException($"Template {RoleTemplates[t].Code} names unknown permission {code}.");
                links.Add(new RoleTemplatePermission
                {
                    Id = Id(3, (t + 1) * 1000 + p + 1), RoleTemplateId = Id(2, t + 1), PermissionId = Id(1, p + 1),
                    CreatedAt = SeededAt, UpdatedAt = SeededAt,
                });
            }

        mb.Entity<RoleTemplatePermission>().HasData(links);

        mb.Entity<Plan>().HasData(Plans.Select((p, i) => new Plan
        {
            Id = Id(5, i + 1), Code = p.Code, Name = p.Name, MonthlyPrice = p.MonthlyPrice, CreatedAt = SeededAt, UpdatedAt = SeededAt,
        }));
        mb.Entity<Theme>().HasData(Themes.Select((t, i) => new Theme
        {
            Id = Id(4, i + 1), Code = t.Code, Name = t.Name, LayoutJson = "{\"layout\":\"" + t.Code + "\"}", IsActive = true,
            CreatedAt = SeededAt, UpdatedAt = SeededAt,
        }));
    }
}
