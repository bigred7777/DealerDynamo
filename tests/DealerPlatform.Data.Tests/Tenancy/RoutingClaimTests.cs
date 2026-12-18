using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Data.Web;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Tenancy;

/// <summary>
/// Ruling R14: verifying or assigning anything that routes pre-tenant traffic is not a dp_app write. The app login can neither
/// create nor move a route (verified hostname, identity subject, inbound address); dp_platform does it through procedures that
/// act only inside the tenant in SESSION_CONTEXT.
/// </summary>
[Collection("sql")]
public class RoutingClaimTests(SqlServerFixture sql)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private static readonly string[] Procedures =
    [
        "EXEC web.usp_VerifySiteDomain @SiteDomainId = @id",
        "EXEC platform.usp_LinkIdentity @UserId = @id, @Subject = N'x'",
        "EXEC integration.usp_AssignInboundAddress @RooftopId = @id, @Kind = N'Email', @Address = N'x@y.test', @Purpose = N'leads'",
        "EXEC integration.usp_RetireInboundAddress @InboundAddressId = @id",
    ];

    private async Task<(Guid Tenant, Guid Rooftop, Guid Site)> SiteAsync()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Claims " + Unique());
        Guid theme;
        await using (var admin = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString))
        {
            var th = new Theme { Code = "t-" + Unique(), Name = "Theme", LayoutJson = "{}", IsActive = true };
            admin.Add(th);
            await admin.SaveChangesAsync();
            theme = th.Id;
        }

        await using var db = TenantScope.Create(sql, t);
        var site = new Site { TenantId = t, RooftopId = r, Name = "Main", Status = SiteStatus.Draft, ThemeId = theme, DefaultLocale = "en-US" };
        db.Add(site);
        await db.SaveChangesAsync();
        return (t, r, site.Id);
    }

    private async Task<int> HostRoutesAsync(string host) =>
        (int)(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COUNT(*) FROM web.HostnameRoute WHERE Hostname = @h", ("@h", host)))!;

    private async Task<Guid?> IdentityRouteTenantAsync(string subject) =>
        (Guid?)await Db.ScalarAsync(sql.AdminConnectionString, "SELECT TenantId FROM platform.IdentityRoute WHERE IdentityProviderSubject = @s", ("@s", subject));

    private async Task<Guid?> InboundRouteTenantAsync(string kind, string address) =>
        (Guid?)await Db.ScalarAsync(sql.AdminConnectionString, "SELECT TenantId FROM integration.InboundRoute WHERE Kind = @k AND Address = @a", ("@k", kind), ("@a", address));

    private static void AssertDenied(SqlException e) => Assert.True(Db.IsPermissionDenied(e), $"expected 229/230, got {e.Number}: {e.Message}");

    // ---- web.SiteDomain ----

    [Fact]
    public async Task App_insert_of_already_verified_domain_throws_and_routes_nothing()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await using var db = TenantScope.Create(sql, t);
        db.Add(new SiteDomain { TenantId = t, SiteId = s, Hostname = host, VerifiedAt = DateTime.UtcNow });
        var e = Assert.IsType<SqlException>((await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync())).InnerException);
        Assert.Equal(50042, e.Number);
        Assert.Equal(0, await HostRoutesAsync(host));
    }

    [Fact]
    public async Task App_cannot_update_verified_at_or_hostname()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var id = Guid.NewGuid();
        await Db.ExecAsync(conn, """
            INSERT web.SiteDomain (Id, TenantId, SiteId, Hostname, IsPrimary, TlsStatus, CreatedAt, UpdatedAt)
            VALUES (@id, @t, @s, @h, 0, N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@id", id), ("@t", t), ("@s", s), ("@h", host));

        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE web.SiteDomain SET VerifiedAt = SYSUTCDATETIME() WHERE Id = @id", ("@id", id))));
        Assert.Equal(0, await HostRoutesAsync(host));

        // Once verified, renaming would re-route the verified hostname: a hostname change is a new row.
        await Routing.VerifySiteDomainAsync(sql, t, id);
        Assert.Equal(1, await HostRoutesAsync(host));
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE web.SiteDomain SET Hostname = @h WHERE Id = @id", ("@h", $"{Unique()}.example.test"), ("@id", id))));
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE web.SiteDomain SET VerifiedAt = NULL WHERE Id = @id", ("@id", id))));
        // Ordinary columns stay writable.
        Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE web.SiteDomain SET TlsStatus = N'Issued', IsPrimary = 1 WHERE Id = @id", ("@id", id)));
    }

    [Fact]
    public async Task Platform_verifies_domain_and_route_appears()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var domain = new SiteDomain { TenantId = t, SiteId = s, Hostname = host };
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(domain);
            await db.SaveChangesAsync();
        }

        await Routing.VerifySiteDomainAsync(sql, t, domain.Id);
        Assert.Equal(1, await HostRoutesAsync(host));
        await using var check = TenantScope.Create(sql, t);
        Assert.NotNull((await check.Set<SiteDomain>().SingleAsync(x => x.Id == domain.Id)).VerifiedAt);

        // Another tenant's platform session cannot verify it (it acts only inside its own tenant).
        var (other, _, _) = await SiteAsync();
        var e = await Assert.ThrowsAsync<SqlException>(() => Routing.VerifySiteDomainAsync(sql, other, domain.Id));
        Assert.Equal(50041, e.Number);
    }

    // ---- ruling R18: soft delete forfeits verification ----

    private async Task<Guid> VerifiedDomainAsync(Guid t, Guid s, string host)
    {
        var d = new SiteDomain { TenantId = t, SiteId = s, Hostname = host };
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(d);
            await db.SaveChangesAsync();
        }

        await Routing.VerifySiteDomainAsync(sql, t, d.Id);
        Assert.Equal(1, await HostRoutesAsync(host));
        return d.Id;
    }

    private async Task<DateTime?> VerifiedAtAsync(Guid t, Guid domainId)
    {
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        return (DateTime?)await Db.ScalarAsync(conn, "SELECT VerifiedAt FROM web.SiteDomain WHERE Id = @id", ("@id", domainId));
    }

    private async Task SetDomainDeletedAsync(Guid t, Guid domainId, bool deleted)
    {
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE web.SiteDomain SET IsDeleted = @d WHERE Id = @id", ("@d", deleted), ("@id", domainId)));
    }

    private async Task SetSiteDeletedAsync(Guid t, Guid siteId, bool deleted)
    {
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE web.Site SET IsDeleted = @d WHERE Id = @id", ("@d", deleted), ("@id", siteId)));
    }

    [Fact]
    public async Task App_undelete_of_domain_does_not_restore_route()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var id = await VerifiedDomainAsync(t, s, host);

        await SetDomainDeletedAsync(t, id, true);
        Assert.Equal(0, await HostRoutesAsync(host));
        Assert.Null(await VerifiedAtAsync(t, id)); // the soft delete forfeited the verification

        await SetDomainDeletedAsync(t, id, false);
        Assert.Equal(0, await HostRoutesAsync(host));
        Assert.Null(await VerifiedAtAsync(t, id));
    }

    [Fact]
    public async Task App_undelete_of_site_does_not_restore_routes()
    {
        var (t, _, s) = await SiteAsync();
        var h1 = $"{Unique()}.example.test";
        var h2 = $"{Unique()}.example.test";
        var d1 = await VerifiedDomainAsync(t, s, h1);
        var d2 = await VerifiedDomainAsync(t, s, h2);

        await SetSiteDeletedAsync(t, s, true);
        Assert.Equal(0, await HostRoutesAsync(h1) + await HostRoutesAsync(h2));
        Assert.Null(await VerifiedAtAsync(t, d1));
        Assert.Null(await VerifiedAtAsync(t, d2));

        await SetSiteDeletedAsync(t, s, false);
        Assert.Equal(0, await HostRoutesAsync(h1) + await HostRoutesAsync(h2));

        // Touching a domain row afterwards (the route trigger recomputes) still routes nothing.
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        await Db.ExecAsync(conn, "UPDATE web.SiteDomain SET TlsStatus = N'Issued' WHERE SiteId = @s", ("@s", s));
        Assert.Equal(0, await HostRoutesAsync(h1) + await HostRoutesAsync(h2));
    }

    [Fact]
    public async Task Reverify_after_undelete_restores_route()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var id = await VerifiedDomainAsync(t, s, host);
        await SetDomainDeletedAsync(t, id, true);
        await SetDomainDeletedAsync(t, id, false);

        await Routing.VerifySiteDomainAsync(sql, t, id);
        Assert.Equal(1, await HostRoutesAsync(host));
        Assert.NotNull(await VerifiedAtAsync(t, id));

        // Same through a site delete / undelete; and a domain of a deleted site cannot be verified.
        await SetSiteDeletedAsync(t, s, true);
        Assert.Equal(50041, (await Assert.ThrowsAsync<SqlException>(() => Routing.VerifySiteDomainAsync(sql, t, id))).Number);
        await SetSiteDeletedAsync(t, s, false);
        Assert.Equal(0, await HostRoutesAsync(host));
        await Routing.VerifySiteDomainAsync(sql, t, id);
        Assert.Equal(1, await HostRoutesAsync(host));
    }

    [Fact]
    public async Task Released_hostname_cannot_be_recaptured_by_undelete()
    {
        var (a, _, sa) = await SiteAsync();
        var (b, _, sb) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var aDomain = await VerifiedDomainAsync(a, sa, host);
        await SetDomainDeletedAsync(a, aDomain, true);

        // B claims and verifies the released hostname.
        var bDomain = await VerifiedDomainAsync(b, sb, host);
        Assert.Equal(b, (Guid?)await Db.ScalarAsync(sql.AdminConnectionString, "SELECT TenantId FROM web.HostnameRoute WHERE Hostname = @h", ("@h", host)));

        // A undeletes its old row: it comes back unverified and unrouted; B keeps the route.
        await SetDomainDeletedAsync(a, aDomain, false);
        Assert.Null(await VerifiedAtAsync(a, aDomain));
        Assert.Equal(1, await HostRoutesAsync(host));
        Assert.Equal(b, (Guid?)await Db.ScalarAsync(sql.AdminConnectionString, "SELECT TenantId FROM web.HostnameRoute WHERE Hostname = @h", ("@h", host)));
        Assert.NotNull(await VerifiedAtAsync(b, bDomain));

        // Same with A's whole site deleted and undeleted.
        var (c, _, sc) = await SiteAsync();
        var host2 = $"{Unique()}.example.test";
        var cDomain = await VerifiedDomainAsync(c, sc, host2);
        await SetSiteDeletedAsync(c, sc, true);
        await VerifiedDomainAsync(b, sb, host2);
        await SetSiteDeletedAsync(c, sc, false);
        Assert.Null(await VerifiedAtAsync(c, cDomain));
        Assert.Equal(b, (Guid?)await Db.ScalarAsync(sql.AdminConnectionString, "SELECT TenantId FROM web.HostnameRoute WHERE Hostname = @h", ("@h", host2)));
    }

    // ---- platform.User ----

    [Fact]
    public async Task App_insert_of_user_with_subject_throws_and_routes_nothing()
    {
        var (victim, _) = await TestData.SeedTenantAsync(sql, "Victim " + Unique());
        var (attacker, _) = await TestData.SeedTenantAsync(sql, "Attacker " + Unique());
        var subject = "sub-" + Unique();
        await using (var db = TenantScope.Create(sql, victim))
        {
            var u = await TestPeople.NewAsync(sql, victim, Unique() + "@x.test", "V", UserStatus.Active);
            db.Add(u);
            await db.SaveChangesAsync();
            await Routing.LinkIdentityAsync(sql, victim, u.Id, subject);
        }

        // The attacker tries to capture the victim's subject: blocked by the guard, before any unique violation can leak it.
        await using var adb = TenantScope.Create(sql, attacker);
        var captor = await TestPeople.NewAsync(sql, attacker, Unique() + "@x.test", "A", UserStatus.Active);
        captor.IdentityProviderSubject = subject;
        adb.Add(captor);
        var e = Assert.IsType<SqlException>((await Assert.ThrowsAsync<DbUpdateException>(() => adb.SaveChangesAsync())).InnerException);
        Assert.Equal(50043, e.Number);
        Assert.Equal(victim, await IdentityRouteTenantAsync(subject));
    }

    [Fact]
    public async Task App_cannot_update_identity_subject()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Subj " + Unique());
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var id = Guid.NewGuid();
        // Hand-built on purpose: the test is the app login's own column grants on a raw INSERT and UPDATE of platform.User.
        // Made-up ciphertext and fingerprint (never decrypted here); the plain columns keep their defaults, as the application leaves them.
        await Db.ExecAsync(conn, """
            INSERT platform.[User] (Id, TenantId, Status, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, CreatedAt, UpdatedAt)
            VALUES (@id, @t, N'Active', @e, @n, N'dek-test', @f, SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@id", id), ("@t", t), ("@e", System.Security.Cryptography.RandomNumberGenerator.GetBytes(40)),
            ("@n", System.Security.Cryptography.RandomNumberGenerator.GetBytes(30)), ("@f", System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        var subject = "sub-" + Unique();
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(conn, "UPDATE platform.[User] SET IdentityProviderSubject = @s WHERE Id = @id", ("@s", subject), ("@id", id))));
        Assert.Null(await IdentityRouteTenantAsync(subject));
        Assert.Equal(1, await Db.ExecAsync(conn, "UPDATE platform.[User] SET Status = N'Disabled' WHERE Id = @id", ("@id", id)));
    }

    [Fact]
    public async Task Platform_links_identity_and_route_appears()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Link " + Unique());
        var user = await TestPeople.NewAsync(sql, t, Unique() + "@x.test", "U", UserStatus.Active);
        await using (var db = TenantScope.Create(sql, t))
        {
            db.Add(user);
            await db.SaveChangesAsync();
        }

        var subject = "sub-" + Unique();
        await Routing.LinkIdentityAsync(sql, t, user.Id, subject);
        Assert.Equal(t, await IdentityRouteTenantAsync(subject));

        var (other, _) = await TestData.SeedTenantAsync(sql, "Other " + Unique());
        Assert.Equal(50041, (await Assert.ThrowsAsync<SqlException>(() => Routing.LinkIdentityAsync(sql, other, user.Id, "sub-" + Unique()))).Number);

        await Routing.LinkIdentityAsync(sql, t, user.Id, null); // unlink
        Assert.Null(await IdentityRouteTenantAsync(subject));
    }

    // ---- integration.InboundAddress ----

    [Fact]
    public async Task App_cannot_insert_or_change_inbound_addresses()
    {
        var (victim, vr) = await TestData.SeedTenantAsync(sql, "Victim " + Unique());
        var (attacker, ar) = await TestData.SeedTenantAsync(sql, "Attacker " + Unique());
        var address = $"leads-{Unique()}@mail.example.test";
        var id = await Routing.AssignInboundAddressAsync(sql, victim, vr, "Email", address);

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, attacker);
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, """
            INSERT integration.InboundAddress (Id, TenantId, RooftopId, Kind, Address, Purpose, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @r, N'Email', @a, N'leads', SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@t", attacker), ("@r", ar), ("@a", "other-" + address))));
        Assert.Equal(victim, await InboundRouteTenantAsync("Email", address));

        await using var own = await Db.OpenAsync(sql.AppConnectionString, victim);
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(own, "UPDATE integration.InboundAddress SET IsDeleted = 1 WHERE Id = @id", ("@id", id))));
        AssertDenied(await Assert.ThrowsAsync<SqlException>(() =>
            Db.ExecAsync(own, "DELETE integration.InboundAddress WHERE Id = @id", ("@id", id))));
        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(own, "SELECT COUNT(*) FROM integration.InboundAddress WHERE Id = @id", ("@id", id))));
    }

    [Fact]
    public async Task Platform_assigns_and_retires_inbound_address()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Assign " + Unique());
        var address = $"Leads-{Unique()}@Mail.Example.Test";
        var id = await Routing.AssignInboundAddressAsync(sql, t, r, "Email", "  " + address + " ");
        Assert.Equal(t, await InboundRouteTenantAsync("Email", address.ToLowerInvariant())); // stored normalised

        // A rooftop of another tenant is refused.
        var (other, otherRooftop) = await TestData.SeedTenantAsync(sql, "Other " + Unique());
        Assert.Equal(50041, (await Assert.ThrowsAsync<SqlException>(() =>
            Routing.AssignInboundAddressAsync(sql, t, otherRooftop, "Email", $"x-{Unique()}@mail.example.test"))).Number);
        Assert.Equal(50041, (await Assert.ThrowsAsync<SqlException>(() => Routing.RetireInboundAddressAsync(sql, other, id))).Number);

        await Routing.RetireInboundAddressAsync(sql, t, id);
        Assert.Null(await InboundRouteTenantAsync("Email", address.ToLowerInvariant()));
    }

    // ---- the procedures ----

    [Fact]
    public async Task App_cannot_execute_the_routing_procedures()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Exec " + Unique());
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        foreach (var proc in Procedures)
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, proc, ("@id", Guid.NewGuid())));
            Assert.True(e.Number == 229, $"{proc}: expected 229, got {e.Number}: {e.Message}");
        }
    }

    [Fact]
    public async Task Routing_procedures_refuse_without_tenant_context()
    {
        await using var conn = await Db.OpenAsync(sql.PlatformConnectionString);
        foreach (var proc in Procedures)
        {
            var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, proc, ("@id", Guid.NewGuid())));
            Assert.True(e.Number == 50040, $"{proc}: expected 50040, got {e.Number}: {e.Message}");
        }
    }
}
