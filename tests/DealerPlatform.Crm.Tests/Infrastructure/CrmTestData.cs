using DealerPlatform.Crm.Campaigns;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Platform;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Crm.Tests.Infrastructure;

public static class CrmTestData
{
    /// <summary>Unsubscribe tokens keyed like the test API host (<see cref="ApiFactory.UnsubscribeSigningKey"/>).</summary>
    public static UnsubscribeTokens Tokens() =>
        new(new UnsubscribeOptions { SigningKey = ApiFactory.UnsubscribeSigningKey, PublicBaseUrl = ApiFactory.UnsubscribePublicBaseUrl });

    /// <summary>A tenant with two rooftops (A from <see cref="TestData.SeedTenantAsync"/>, plus B).</summary>
    public static async Task<(Guid TenantId, Guid RooftopA, Guid RooftopB)> TenantAsync(SqlServerFixture sql, string prefix = "Crm")
    {
        var (tenantId, a) = await TestData.SeedTenantAsync(sql, prefix + " " + Guid.NewGuid().ToString("N")[..10]);
        var b = Guid.NewGuid();
        await using var db = TenantScope.Create(sql, tenantId);
        db.Add(new Rooftop { Id = b, TenantId = tenantId, Name = "Second", DealerCode = "D-" + b.ToString("N")[..8] });
        await db.SaveChangesAsync();
        return (tenantId, a, b);
    }

    /// <summary>A customer with the given (already normalised) contact points, inserted as dp_app.</summary>
    public static async Task<Guid> CustomerAsync(
        SqlServerFixture sql, Guid tenantId, string? firstName, string? lastName, string[]? emails = null, string[]? phones = null)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var customer = new Customer { TenantId = tenantId, Type = CustomerType.Individual, FirstName = firstName, LastName = lastName };
        db.Add(customer);
        foreach (var (address, i) in (emails ?? []).Select((e, i) => (e, i)))
            db.Add(new CustomerEmail { TenantId = tenantId, CustomerId = customer.Id, Address = address, Label = ContactLabel.Home, IsPrimary = i == 0 });
        foreach (var (number, i) in (phones ?? []).Select((p, i) => (p, i)))
            db.Add(new CustomerPhone { TenantId = tenantId, CustomerId = customer.Id, Number = number, Label = ContactLabel.Mobile, IsPrimary = i == 0 });
        await db.SaveChangesAsync();
        return customer.Id;
    }

    /// <summary>A tenant role holding <paramref name="permissions"/>, assigned to the user at each rooftop.</summary>
    public static async Task<Guid> GrantAsync(SqlServerFixture sql, Guid tenantId, Guid userId, string[] permissions, params Guid[] rooftops)
    {
        await using var db = TenantScope.Create(sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "R " + Guid.NewGuid().ToString("N")[..10] };
        db.Add(role);
        foreach (var permissionId in await db.Set<Permission>().Where(p => permissions.Contains(p.Code)).Select(p => p.Id).ToListAsync())
            db.Add(new RolePermission { TenantId = tenantId, RoleId = role.Id, PermissionId = permissionId });
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
        return role.Id;
    }
}
