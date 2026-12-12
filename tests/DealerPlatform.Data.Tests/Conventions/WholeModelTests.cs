using DealerPlatform.Data.Common;
using DealerPlatform.Data.Tenancy;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DealerPlatform.Data.Tests.Conventions;

/// <summary>Checks that hold for the whole model and the migrated database, so a table added later cannot slip past them.</summary>
[Collection("sql")]
public class WholeModelTests(SqlServerFixture sql)
{
    private static readonly string[] KnownSchemas =
        ["platform", "crm", "inventory", "sales", "fi", "service", "parts", "accounting", "web", "integration", "conversion", "chat",
         "security", "identity"]; // identity: AccountsDbContext (the account store), not part of PlatformDbContext's model

    private static readonly string[] FinancialSchemas = ["sales", "fi", "accounting", "parts", "service"];

    /// <summary>The only cascading foreign keys: rows that cannot exist without their parent and carry no financial history.</summary>
    private static readonly string[] OwnedChildren =
    [
        "crm.CustomerAddress -> crm.Customer",
        "crm.CustomerEmail -> crm.Customer",
        "crm.CustomerPhone -> crm.Customer",
        "crm.Message -> crm.Conversation",
    ];

    private PlatformDbContext NewContext()
        => new(new DbContextOptionsBuilder<PlatformDbContext>().UseSqlServer(sql.AdminConnectionString).Options, new NullTenantContext());

    private IModel Model(PlatformDbContext db) => db.GetService<IDesignTimeModel>().Model;

    private static string Table(IReadOnlyEntityType t) => $"{t.GetSchema()}.{t.GetTableName()}";

    private static bool IsTenantOwned(IReadOnlyEntityType t) => typeof(TenantEntity).IsAssignableFrom(t.ClrType);

    [Fact]
    public void Every_fk_between_tenant_entities_includes_tenant_id()
    {
        using var db = NewContext();
        var bad = Model(db).GetEntityTypes()
            .SelectMany(t => t.GetForeignKeys())
            .Where(fk => IsTenantOwned(fk.DeclaringEntityType) && IsTenantOwned(fk.PrincipalEntityType))
            .Where(fk => fk.Properties[0].Name != nameof(TenantEntity.TenantId))
            .Select(fk => $"{Table(fk.DeclaringEntityType)} -> {Table(fk.PrincipalEntityType)}")
            .ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public async Task Hand_written_same_page_fk_exists()
    {
        var count = await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = N'FK_Page_PublishedVersion_SamePage' AND parent_object_id = OBJECT_ID(N'web.Page')");
        Assert.Equal(1, Convert.ToInt32(count));
    }

    [Fact]
    public void No_cascade_delete_into_financial_schemas()
    {
        using var db = NewContext();
        var bad = Model(db).GetEntityTypes()
            .SelectMany(t => t.GetForeignKeys())
            .Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade && FinancialSchemas.Contains(fk.DeclaringEntityType.GetSchema()))
            .Select(fk => $"{Table(fk.DeclaringEntityType)} -> {Table(fk.PrincipalEntityType)}")
            .ToList();
        Assert.Empty(bad);
    }

    [Fact]
    public void Cascade_fks_are_exactly_the_owned_children()
    {
        using var db = NewContext();
        var actual = Model(db).GetEntityTypes()
            .SelectMany(t => t.GetForeignKeys())
            .Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade)
            .Select(fk => $"{Table(fk.DeclaringEntityType)} -> {Table(fk.PrincipalEntityType)}")
            .Order()
            .ToList();
        Assert.Equal(OwnedChildren.Order().ToList(), actual);
    }

    [Fact]
    public async Task Every_json_column_has_isjson_check()
    {
        using var db = NewContext();
        var jsonColumns = Model(db).GetEntityTypes()
            .SelectMany(t => t.GetProperties().Where(p => p.Name.EndsWith("Json", StringComparison.Ordinal))
                .Select(p => (Table: Table(t), Column: p.GetColumnName())))
            .ToList();
        Assert.NotEmpty(jsonColumns);

        var rows = await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT OBJECT_SCHEMA_NAME(parent_object_id) + N'.' + OBJECT_NAME(parent_object_id), definition FROM sys.check_constraints");
        var checks = rows.Select(r => (Table: (string)r[0]!, Definition: (string)r[1]!)).ToList();
        var missing = jsonColumns
            .Where(c => !checks.Any(k => k.Table == c.Table
                && k.Definition.Contains("isjson", StringComparison.OrdinalIgnoreCase)
                && k.Definition.Contains($"[{c.Column}]", StringComparison.OrdinalIgnoreCase)))
            .Select(c => $"{c.Table}.{c.Column}")
            .ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public async Task Every_table_is_in_a_known_schema()
    {
        using var db = NewContext();
        var modelSchemas = Model(db).GetEntityTypes().Select(t => t.GetSchema()).Distinct();
        Assert.All(modelSchemas, s => Assert.Contains(s, KnownSchemas));

        var rows = await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT s.name, t.name FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id WHERE t.name <> N'__EFMigrationsHistory'");
        var stray = rows.Where(r => !KnownSchemas.Contains((string)r[0]!)).Select(r => $"{r[0]}.{r[1]}").ToList();
        Assert.Empty(stray);
    }

    [Fact]
    public void Model_has_no_pending_changes()
    {
        using var db = NewContext();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Every_database_trigger_is_declared_in_model()
    {
        using var db = NewContext();
        var declared = Model(db).GetEntityTypes()
            .SelectMany(t => t.GetDeclaredTriggers().Select(g => $"{Table(t)}.{g.ModelName}"))
            .ToHashSet();

        var rows = await Db.QueryAsync(sql.AdminConnectionString,
            "SELECT OBJECT_SCHEMA_NAME(parent_id) + N'.' + OBJECT_NAME(parent_id) + N'.' + name FROM sys.triggers WHERE parent_class = 1 AND is_ms_shipped = 0");
        var actual = rows.Select(r => (string)r[0]!).ToHashSet();

        Assert.Empty(actual.Except(declared));
        Assert.Empty(declared.Except(actual));
    }
}
