using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Platform;

[Collection("sql")]
public class PlatformSchemaTests(SqlServerFixture sql)
{
    /// <summary>Tenant scope on the app login: these tests run under RLS and dp_app's grants.</summary>
    private PlatformDbContext As(Guid tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task Duplicate_dealer_code_in_a_tenant_throws()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Dup " + Unique());
        await using var db = As(t);
        db.Add(new Rooftop { TenantId = t, Name = "A", DealerCode = "SAME" });
        await db.SaveChangesAsync();
        await using var db2 = As(t);
        db2.Add(new Rooftop { TenantId = t, Name = "B", DealerCode = "SAME" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
    }

    [Fact]
    public async Task Same_dealer_code_under_two_tenants_succeeds()
    {
        var (t1, _) = await TestData.SeedTenantAsync(sql, "T1 " + Unique());
        var (t2, _) = await TestData.SeedTenantAsync(sql, "T2 " + Unique());
        var code = "X-" + Unique();
        foreach (var t in new[] { t1, t2 })
        {
            await using var db = As(t);
            db.Add(new Rooftop { TenantId = t, Name = "R", DealerCode = code });
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task Department_with_other_tenants_rooftop_fails_composite_fk()
    {
        var (t1, _) = await TestData.SeedTenantAsync(sql, "T1 " + Unique());
        var (t2, rooftop2) = await TestData.SeedTenantAsync(sql, "T2 " + Unique());
        await using var db = As(t1);
        db.Add(new Department { TenantId = t1, RooftopId = rooftop2, Type = DepartmentType.Service, Name = "Service" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Department_in_own_rooftop_succeeds()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        await using var db = As(t);
        db.Add(new Department { TenantId = t, RooftopId = rooftop, Type = DepartmentType.Parts, Name = "Parts" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Duplicate_number_sequence_scope_and_kind_throws()
    {
        var (t, rooftop) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        await using var db = As(t);
        db.Add(new NumberSequence { TenantId = t, ScopeType = SequenceScope.Rooftop, ScopeId = rooftop, Kind = SequenceKind.Deal, NextValue = 1 });
        await db.SaveChangesAsync();
        await using var db2 = As(t);
        db2.Add(new NumberSequence { TenantId = t, ScopeType = SequenceScope.Rooftop, ScopeId = rooftop, Kind = SequenceKind.Deal, NextValue = 5 });
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
    }

    [Fact]
    public async Task Outbox_payload_must_be_json()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        await using var db = As(t);
        db.Add(new OutboxMessage
        {
            TenantId = t, Type = "x", RoutingKey = "k", CorrelationId = Guid.NewGuid(),
            PayloadJson = "not json", OccurredAt = DateTime.UtcNow
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Outbox_json_payload_is_accepted()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        await using var db = As(t);
        db.Add(new OutboxMessage
        {
            TenantId = t, Type = "x", RoutingKey = "k", CorrelationId = Guid.NewGuid(),
            PayloadJson = "{\"a\":1}", OccurredAt = DateTime.UtcNow
        });
        await db.SaveChangesAsync();
    }

    private async Task<(Guid UserId, Guid TenantId)> ResolveAsync(string subject)
    {
        await using var db = As(Guid.NewGuid());
        var rows = await db.Database.SqlQuery<RouteRow>($"EXEC platform.usp_ResolveIdentity @Subject={subject}").ToListAsync();
        var row = Assert.Single(rows);
        return (row.UserId, row.TenantId);
    }

    private sealed class RouteRow { public Guid TenantId { get; set; } public Guid UserId { get; set; } }

    [Fact]
    public async Task User_insert_creates_identity_route()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        var subject = "sub-" + Unique();
        await using var db = As(t);
        var user = new User { TenantId = t, Email = Unique() + "@x.test", DisplayName = "U", Status = UserStatus.Active, IdentityProviderSubject = subject };
        db.Add(user);
        await db.SaveChangesAsync();

        Assert.Equal((user.Id, t), await ResolveAsync(subject));
    }

    [Fact]
    public async Task User_subject_change_moves_route()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        var oldSubject = "old-" + Unique();
        var newSubject = "new-" + Unique();
        await using var db = As(t);
        var user = new User { TenantId = t, Email = Unique() + "@x.test", DisplayName = "U", Status = UserStatus.Active, IdentityProviderSubject = oldSubject };
        db.Add(user);
        await db.SaveChangesAsync();

        user.IdentityProviderSubject = newSubject;
        await db.SaveChangesAsync();

        Assert.Equal((user.Id, t), await ResolveAsync(newSubject));
        await using var db2 = As(Guid.NewGuid());
        Assert.Empty(await db2.Database.SqlQuery<RouteRow>($"EXEC platform.usp_ResolveIdentity @Subject={oldSubject}").ToListAsync());
    }

    [Fact]
    public async Task Same_subject_in_two_tenants_throws()
    {
        var (t1, _) = await TestData.SeedTenantAsync(sql, "T1 " + Unique());
        var (t2, _) = await TestData.SeedTenantAsync(sql, "T2 " + Unique());
        var subject = "shared-" + Unique();
        await using var db1 = As(t1);
        db1.Add(new User { TenantId = t1, Email = "a@x.test", DisplayName = "A", Status = UserStatus.Active, IdentityProviderSubject = subject });
        await db1.SaveChangesAsync();
        await using var db2 = As(t2);
        db2.Add(new User { TenantId = t2, Email = "a@x.test", DisplayName = "A", Status = UserStatus.Active, IdentityProviderSubject = subject });
        await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
    }

    [Fact]
    public async Task User_delete_removes_route()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        var subject = "del-" + Unique();
        await using var db = As(t);
        var user = new User { TenantId = t, Email = Unique() + "@x.test", DisplayName = "U", Status = UserStatus.Active, IdentityProviderSubject = subject };
        db.Add(user);
        await db.SaveChangesAsync();
        db.Remove(user);
        await db.SaveChangesAsync();
        await using var db2 = As(Guid.NewGuid());
        Assert.Empty(await db2.Database.SqlQuery<RouteRow>($"EXEC platform.usp_ResolveIdentity @Subject={subject}").ToListAsync());
    }

    [Fact]
    public async Task Provision_roles_copies_templates_and_is_idempotent()
    {
        var code = "TPL" + Unique()[..8];
        var permCode = "test." + Unique();
        // Global reference rows are read-only to dp_app; seed them as admin.
        await using (var setup = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString))
        {
            var perm = new Permission { Code = permCode, Description = "test" };
            var template = new RoleTemplate { Code = code, Name = "Template " + code };
            setup.AddRange(perm, template);
            await setup.SaveChangesAsync();
            setup.Add(new RoleTemplatePermission { RoleTemplateId = template.Id, PermissionId = perm.Id });
            await setup.SaveChangesAsync();
        }

        var (t, _) = await TestData.SeedTenantAsync(sql, "T " + Unique());
        int templateCount;
        await using (var db = As(t))
        {
            templateCount = await db.Set<RoleTemplate>().CountAsync();
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
        }

        await using var check = As(t);
        Assert.Equal(templateCount, await check.Set<Role>().CountAsync(r => r.TenantId == t));
        var role = await check.Set<Role>().SingleAsync(r => r.TenantId == t && r.TemplateCode == code);
        Assert.Equal(1, await check.Set<RolePermission>().CountAsync(rp => rp.TenantId == t && rp.RoleId == role.Id));
    }

    [Fact]
    public async Task Provision_roles_without_tenant_context_throws()
    {
        await using var db = TenantScope.Create(sql, null);
        await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles"));
    }
}
