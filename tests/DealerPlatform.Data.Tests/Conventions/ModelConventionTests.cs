using DealerPlatform.Data.Common;
using DealerPlatform.Data.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DealerPlatform.Data.Tests.Conventions;

public class Parent : TenantEntity
{
    public string Name { get; set; } = "";
    public decimal Amount { get; set; }
    public string Code { get; set; } = "";
    public decimal Rate { get; set; }
    public decimal? OptionalAmount { get; set; }
}

public class Child : TenantEntity
{
    public Guid ParentId { get; set; }
    public int Line { get; set; }
}

public class Detail : TenantEntity
{
    public Guid ParentId { get; set; }
    public int Line { get; set; }
}

public class Note : TenantEntity, ISoftDeletable
{
    public bool IsDeleted { get; set; }
    public Guid ParentId { get; set; }
}

public class Link : TenantEntity
{
    public Guid ParentId { get; set; }
}

public class GlobalThing : Entity
{
    public string Label { get; set; } = "";
}

public class Piece : TenantEntity
{
    public Guid ParentId { get; set; }
}

/// <summary>Test-only context: registers throwaway entities, then lets the base apply conventions last.</summary>
public sealed class ConventionTestContext(DbContextOptions<ConventionTestContext> options)
    : PlatformDbContext(options, new NullTenantContext())
{
    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Parent>(e =>
        {
            e.Property(p => p.Code).HasMaxLength(40);
            e.Property(p => p.Rate).HasPrecision(9, 6);
        });
        mb.Entity<Child>(e =>
        {
            e.HasOne<Parent>().WithMany().HasForeignKey(c => c.ParentId);
            e.HasAlternateKey(c => new { c.TenantId, c.ParentId, c.Line });
        });
        mb.Entity<Detail>(e =>
            e.HasOne<Child>().WithMany()
                .HasForeignKey(d => new { d.TenantId, d.ParentId, d.Line })
                .HasPrincipalKey(c => new { c.TenantId, c.ParentId, c.Line }));
        mb.Entity<Note>().HasOne<Parent>().WithMany().HasForeignKey(n => n.ParentId);
        mb.Entity<Link>().HasOne<Parent>().WithMany().HasForeignKey(l => l.ParentId).OnDelete(DeleteBehavior.SetNull);
        mb.Entity<GlobalThing>();
        mb.Entity<Piece>().HasOne<Parent>().WithMany().HasForeignKey(p => p.ParentId).OnDelete(DeleteBehavior.Cascade);
        base.OnModelCreating(mb);
    }
}

public class ModelConventionTests
{
    private static ConventionTestContext NewContext() =>
        new(new DbContextOptionsBuilder<ConventionTestContext>()
            .UseSqlServer("Server=localhost;Database=Unused;TrustServerCertificate=true")
            .Options);

    private static IEntityType Entity<T>(ConventionTestContext db) => db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(T))!;

    [Fact]
    public void Single_property_tenant_fk_becomes_composite()
    {
        using var db = NewContext();
        var fk = Entity<Child>(db).GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(Parent));

        Assert.Equal(["TenantId", "ParentId"], fk.Properties.Select(p => p.Name));
        Assert.Equal(["TenantId", "Id"], fk.PrincipalKey.Properties.Select(p => p.Name));
        Assert.Equal(DeleteBehavior.Restrict, fk.DeleteBehavior);
    }

    [Fact]
    public void Explicit_multi_property_fk_is_left_as_configured()
    {
        using var db = NewContext();
        var fk = Entity<Detail>(db).GetForeignKeys().Single();

        Assert.Equal(["TenantId", "ParentId", "Line"], fk.Properties.Select(p => p.Name));
        Assert.Equal(["TenantId", "ParentId", "Line"], fk.PrincipalKey.Properties.Select(p => p.Name));
    }

    [Fact]
    public void Tenant_alternate_key_is_unique_clustered_and_pk_is_not()
    {
        using var db = NewContext();
        var parent = Entity<Parent>(db);

        var ak = parent.FindKey([parent.FindProperty("TenantId")!, parent.FindProperty("Id")!]);
        Assert.NotNull(ak);
        Assert.Equal("UX_Parent_Tenant_Id", ak.GetName());
        Assert.True(ak.IsClustered());
        Assert.False(parent.FindPrimaryKey()!.IsClustered());
        Assert.Equal(["Id"], parent.FindPrimaryKey()!.Properties.Select(p => p.Name));
    }

    [Fact]
    public void Global_entity_has_no_tenant_key_and_clusters_on_id()
    {
        using var db = NewContext();
        var global = Entity<GlobalThing>(db);

        Assert.Null(global.FindProperty("TenantId"));
        Assert.Single(global.GetKeys());
        Assert.Null(global.FindPrimaryKey()!.IsClustered());
    }

    [Fact]
    public void Unconfigured_string_and_decimal_get_defaults_but_explicit_config_wins()
    {
        using var db = NewContext();
        var parent = Entity<Parent>(db);

        Assert.Equal(100, parent.FindProperty(nameof(Parent.Name))!.GetMaxLength());
        Assert.Equal(40, parent.FindProperty(nameof(Parent.Code))!.GetMaxLength());
        Assert.Equal(19, parent.FindProperty(nameof(Parent.Amount))!.GetPrecision());
        Assert.Equal(4, parent.FindProperty(nameof(Parent.Amount))!.GetScale());
        Assert.Equal(19, parent.FindProperty(nameof(Parent.OptionalAmount))!.GetPrecision());
        Assert.Equal(4, parent.FindProperty(nameof(Parent.OptionalAmount))!.GetScale());
        Assert.Equal(9, parent.FindProperty(nameof(Parent.Rate))!.GetPrecision());
        Assert.Equal(6, parent.FindProperty(nameof(Parent.Rate))!.GetScale());
    }

    [Fact]
    public void Explicit_cascade_is_preserved_and_default_is_restrict()
    {
        using var db = NewContext();

        Assert.Equal(DeleteBehavior.Cascade, Entity<Piece>(db).GetForeignKeys().Single().DeleteBehavior);
        Assert.Equal(DeleteBehavior.Restrict, Entity<Note>(db).GetForeignKeys().Single().DeleteBehavior);
    }

    [Fact]
    public void Explicit_set_null_is_forced_to_restrict()
    {
        using var db = NewContext();

        Assert.Equal(DeleteBehavior.Restrict, Entity<Link>(db).GetForeignKeys().Single().DeleteBehavior);
    }

    [Fact]
    public void RowVersion_and_soft_delete_filter_are_applied()
    {
        using var db = NewContext();
        var rv = Entity<Parent>(db).FindProperty(nameof(DealerPlatform.Data.Common.Entity.RowVersion))!;

        Assert.True(rv.IsConcurrencyToken);
        Assert.Equal(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAddOrUpdate, rv.ValueGenerated);
        Assert.NotEmpty(Entity<Note>(db).GetDeclaredQueryFilters());
        Assert.Empty(Entity<Parent>(db).GetDeclaredQueryFilters());
    }

    [Fact]
    public void Generated_sql_has_expected_shape()
    {
        using var db = NewContext();
        var script = db.Database.GenerateCreateScript();

        Assert.Contains("CONSTRAINT [PK_Parent] PRIMARY KEY NONCLUSTERED ([Id])", script);
        Assert.Contains("CONSTRAINT [UX_Parent_Tenant_Id] UNIQUE CLUSTERED ([TenantId], [Id])", script);
        Assert.Contains("FOREIGN KEY ([TenantId], [ParentId]) REFERENCES [Parent] ([TenantId], [Id])", script);
        Assert.Contains("FOREIGN KEY ([TenantId], [ParentId], [Line]) REFERENCES [Child] ([TenantId], [ParentId], [Line])", script);
        Assert.Contains("[RowVersion] rowversion NOT NULL", script);
        Assert.Contains("[CreatedAt] datetime2(3) NOT NULL", script);
        Assert.Contains("[Amount] decimal(19,4) NOT NULL", script);
        Assert.Contains("[OptionalAmount] decimal(19,4) NULL", script);
        Assert.Contains("[IsDeleted] bit NOT NULL DEFAULT CAST(0 AS bit)", script);
        Assert.Contains("[Name] nvarchar(100) NOT NULL", script);
        Assert.Contains("CONSTRAINT [PK_GlobalThing] PRIMARY KEY ([Id])", script);
        // Only the explicit cascade on Piece; scoped to the test entities because the real model's owned children also cascade.
        Assert.Equal(1, script.Split("REFERENCES [Parent] ([TenantId], [Id]) ON DELETE CASCADE").Length - 1);
    }
}
