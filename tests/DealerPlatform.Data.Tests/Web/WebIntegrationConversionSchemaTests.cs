using DealerPlatform.Data.Interceptors;
using DealerPlatform.Data.Conversion;
using DealerPlatform.Data.Crm;
using DealerPlatform.Data.Integration;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using DealerPlatform.Data.Web;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Data.Tests.Web;

[Collection("sql")]
public class WebIntegrationConversionSchemaTests(SqlServerFixture sql)
{
    private PlatformDbContext As(Guid? tenantId) => TenantScope.Create(sql, tenantId);

    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private sealed class SiteRouteRow { public Guid TenantId { get; set; } public Guid SiteId { get; set; } }
    private sealed class InboundRouteRow { public Guid TenantId { get; set; } public Guid RooftopId { get; set; } public Guid InboundAddressId { get; set; } }

    private static SqlException Sql(DbUpdateException e) => Assert.IsType<SqlException>(e.InnerException);

    private async Task<Guid> ThemeAsync()
    {
        await using var admin = TenantScope.Create(sql, null, connectionString: sql.AdminConnectionString);
        var theme = new Theme { Code = "t-" + Unique(), Name = "Theme", LayoutJson = "{}", IsActive = true };
        admin.Add(theme);
        await admin.SaveChangesAsync();
        return theme.Id;
    }

    private async Task<(Guid Tenant, Guid Rooftop, Guid Site)> SiteAsync(string label = "Web")
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, label + " " + Unique());
        var themeId = await ThemeAsync();
        await using var db = As(t);
        var site = new Site { TenantId = t, RooftopId = r, Name = "Main", Status = SiteStatus.Draft, ThemeId = themeId, DefaultLocale = "en-US" };
        db.Add(site);
        await db.SaveChangesAsync();
        return (t, r, site.Id);
    }

    /// <summary>The app inserts the claim unverified; verification is the platform procedure's job (ruling R14).</summary>
    private async Task<SiteDomain> AddDomainAsync(Guid tenant, Guid site, string hostname, bool verified, bool primary = false)
    {
        var d = new SiteDomain { TenantId = tenant, SiteId = site, Hostname = hostname, IsPrimary = primary };
        await using (var db = As(tenant))
        {
            db.Add(d);
            await db.SaveChangesAsync();
        }

        if (verified)
            await Routing.VerifySiteDomainAsync(sql, tenant, d.Id);
        return d;
    }

    private async Task<List<SiteRouteRow>> ResolveHostAsync(string host, Guid? tenant = null)
    {
        await using var db = As(tenant);
        return await db.Database.SqlQuery<SiteRouteRow>($"EXEC web.usp_ResolveSiteByHostname @Hostname={host}").ToListAsync();
    }

    private async Task<List<InboundRouteRow>> ResolveInboundAsync(string kind, string address, Guid? tenant = null)
    {
        await using var db = As(tenant);
        return await db.Database.SqlQuery<InboundRouteRow>($"EXEC integration.usp_ResolveInbound @Kind={kind}, @Address={address}").ToListAsync();
    }

    private async Task<int> RouteCountAsync(string host) =>
        (int)(await Db.ScalarAsync(sql.AdminConnectionString, "SELECT COUNT(*) FROM web.HostnameRoute WHERE Hostname = @h", ("@h", host)))!;

    // ---- web: hostnames ----

    [Fact]
    public async Task Unverified_claims_do_not_block_other_tenants()
    {
        var (t1, _, s1) = await SiteAsync("A");
        var (t2, _, s2) = await SiteAsync("B");
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t1, s1, host, verified: false);
        await AddDomainAsync(t2, s2, host, verified: false); // no 2601, and no leak that the name is claimed
        await AddDomainAsync(t2, s2, $"{Unique()}.example.test", verified: true);
        Assert.Empty(await ResolveHostAsync(host));
    }

    [Fact]
    public async Task Second_verified_owner_rejected()
    {
        var (t1, _, s1) = await SiteAsync("A");
        var (t2, _, s2) = await SiteAsync("B");
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t1, s1, host, verified: true);
        var claim = await AddDomainAsync(t2, s2, host, verified: false);

        // The app cannot verify its own claim at all ...
        await using var db = As(t2);
        var d = await db.Set<SiteDomain>().SingleAsync(x => x.Id == claim.Id);
        d.VerifiedAt = DateTime.UtcNow;
        Assert.Equal("VerifiedAt", (await Assert.ThrowsAsync<DeniedColumnWriteException>(() => db.SaveChangesAsync())).Column);
        await using (var conn = await Db.OpenAsync(sql.AppConnectionString, t2))
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE web.SiteDomain SET VerifiedAt = SYSUTCDATETIME() WHERE Id = @i", ("@i", claim.Id)));
            Assert.Equal(230, ex.Number); // column-level DENY (security.ColumnDeny)
        }

        // ... and the platform procedure is refused by the one-verified-owner index.
        var verify = await Assert.ThrowsAsync<SqlException>(() => Routing.VerifySiteDomainAsync(sql, t2, claim.Id));
        Assert.Equal(2601, verify.Number);
        Assert.Equal(t1, Assert.Single(await ResolveHostAsync(host)).TenantId);

        // A pre-verified insert is refused too (the filtered unique index is checked before the insert guard trigger runs).
        await using var db2 = As(t2);
        db2.Add(new SiteDomain { TenantId = t2, SiteId = s2, Hostname = host, VerifiedAt = DateTime.UtcNow });
        var direct = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(2601, Sql(direct).Number);
        Assert.Equal(t1, Assert.Single(await ResolveHostAsync(host)).TenantId);
    }

    [Fact]
    public async Task Same_tenant_duplicate_claim_rejected()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t, s, host, verified: false);
        await using var db = As(t);
        db.Add(new SiteDomain { TenantId = t, SiteId = s, Hostname = host });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(2601, Sql(ex).Number);
    }

    [Fact]
    public async Task Soft_deleting_a_site_stops_routing_and_forfeits_verification()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var unverified = $"{Unique()}.example.test";
        await AddDomainAsync(t, s, host, verified: true);
        await AddDomainAsync(t, s, unverified, verified: false);
        Assert.Single(await ResolveHostAsync(host));

        await using var db = As(t);
        var site = await db.Set<Site>().SingleAsync(x => x.Id == s);
        site.IsDeleted = true;
        await db.SaveChangesAsync();
        Assert.Empty(await ResolveHostAsync(host));

        // A domain of a deleted site cannot be verified (ruling R18).
        var late = await AddDomainAsync(t, s, $"{Unique()}.example.test", verified: false);
        Assert.Equal(50041, (await Assert.ThrowsAsync<SqlException>(() => Routing.VerifySiteDomainAsync(sql, t, late.Id))).Number);

        // Undeleting the site restores nothing: the delete forfeited every domain's verification.
        site.IsDeleted = false;
        await db.SaveChangesAsync();
        Assert.Empty(await ResolveHostAsync(host));
        Assert.Empty(await ResolveHostAsync(unverified));
        await using (var check = As(t))
            Assert.All(await check.Set<SiteDomain>().Where(x => x.SiteId == s).ToListAsync(), d => Assert.Null(d.VerifiedAt));
    }

    [Fact]
    public async Task Site_route_trigger_handles_multi_row_updates()
    {
        var (t, _, s1) = await SiteAsync();
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var theme = (Guid)(await Db.ScalarAsync(conn, "SELECT TOP 1 ThemeId FROM web.Site WHERE Id = @s", ("@s", s1)))!;
        var s2 = Guid.NewGuid();
        await Db.ExecAsync(conn, "INSERT web.Site (Id, TenantId, RooftopId, Name, Status, ThemeId, DefaultLocale, CreatedAt, UpdatedAt) SELECT @s2, TenantId, RooftopId, N'Two', Status, ThemeId, DefaultLocale, SYSUTCDATETIME(), SYSUTCDATETIME() FROM web.Site WHERE Id = @s1",
            ("@s1", s1), ("@s2", s2));
        var h1 = $"{Unique()}.example.test";
        var h2 = $"{Unique()}.example.test";
        await AddDomainAsync(t, s1, h1, verified: true);
        await AddDomainAsync(t, s2, h2, verified: true);

        await Db.ExecAsync(conn, "UPDATE web.Site SET IsDeleted = 1");
        Assert.Empty(await ResolveHostAsync(h1));
        Assert.Empty(await ResolveHostAsync(h2));
        // Both sites' domains lost their verification in the one statement, so undeleting restores nothing.
        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM web.SiteDomain WHERE VerifiedAt IS NOT NULL")));
        await Db.ExecAsync(conn, "UPDATE web.Site SET IsDeleted = 0");
        Assert.Empty(await ResolveHostAsync(h1));
        Assert.Empty(await ResolveHostAsync(h2));
        Assert.NotEqual(Guid.Empty, theme);
    }

    [Fact]
    public async Task Deleted_hostname_can_be_claimed_again()
    {
        var (t1, _, s1) = await SiteAsync("A");
        var (t2, _, s2) = await SiteAsync("B");
        var host = $"{Unique()}.example.test";
        var first = await AddDomainAsync(t1, s1, host, verified: true);
        await using (var db = As(t1))
        {
            var d = await db.Set<SiteDomain>().SingleAsync(x => x.Id == first.Id);
            d.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var second = await AddDomainAsync(t2, s2, host, verified: true);
        var row = Assert.Single(await ResolveHostAsync(host));
        Assert.Equal((t2, s2), (row.TenantId, row.SiteId));
        Assert.NotEqual(first.Id, second.Id);
    }

    [Fact]
    public async Task Hostname_must_be_lower_case()
    {
        var (t, _, s) = await SiteAsync();
        await using var db = As(t);
        db.Add(new SiteDomain { TenantId = t, SiteId = s, Hostname = $"{Unique()}.Example.Test" });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(ex).Number);
        Assert.Contains("CK_SiteDomain_Hostname_LowerCase", Sql(ex).Message);
    }

    [Fact]
    public async Task Unverified_domain_is_not_routed()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t, s, host, verified: false);
        Assert.Empty(await ResolveHostAsync(host));
        Assert.Equal(0, await RouteCountAsync(host));
    }

    [Fact]
    public async Task Verifying_domain_adds_route_and_soft_delete_removes_it()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        var domain = await AddDomainAsync(t, s, host, verified: false);

        await Routing.VerifySiteDomainAsync(sql, t, domain.Id);
        await using var db = As(t);
        var d = await db.Set<SiteDomain>().SingleAsync(x => x.Id == domain.Id);
        var row = Assert.Single(await ResolveHostAsync(host));
        Assert.Equal((t, s), (row.TenantId, row.SiteId));

        d.IsDeleted = true;
        await db.SaveChangesAsync();
        Assert.Empty(await ResolveHostAsync(host));

        // Undelete does not restore the route (ruling R18): the delete forfeited the verification; the platform re-verifies.
        d.IsDeleted = false;
        await db.SaveChangesAsync();
        Assert.Empty(await ResolveHostAsync(host));
        await Routing.VerifySiteDomainAsync(sql, t, domain.Id);
        Assert.Single(await ResolveHostAsync(host));

        // Renaming a verified domain would re-route it: the app may not (a new hostname is a new row).
        await using (var rename = As(t))
        {
            var r = await rename.Set<SiteDomain>().SingleAsync(x => x.Id == domain.Id);
            r.Hostname = $"{Unique()}.example.test";
            var denied = await Assert.ThrowsAsync<DeniedColumnWriteException>(() => rename.SaveChangesAsync());
            Assert.Equal("Hostname", denied.Column);
            // The interceptor stops EF first; the database's own column DENY still holds for raw SQL.
            await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
            var raw = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "UPDATE web.SiteDomain SET Hostname = @h WHERE Id = @i", ("@h", $"{Unique()}.example.test"), ("@i", domain.Id)));
            Assert.Equal(230, raw.Number);
        }

        Assert.Single(await ResolveHostAsync(host));

        // (A fresh context: the platform's re-verification changed the row's RowVersion since d was loaded.)
        await using var del = As(t);
        del.HardDelete(await del.Set<SiteDomain>().SingleAsync(x => x.Id == domain.Id));
        await del.SaveChangesAsync();
        Assert.Empty(await ResolveHostAsync(host));
    }

    [Fact]
    public async Task Route_trigger_handles_multi_row_statements()
    {
        var (t, _, s) = await SiteAsync();
        var tag = Unique();
        var hosts = new[] { $"a-{tag}.example.test", $"b-{tag}.example.test", $"c-{tag}.example.test" };
        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await Db.ExecAsync(conn, """
            INSERT web.SiteDomain (Id, TenantId, SiteId, Hostname, IsPrimary, TlsStatus, CreatedAt, UpdatedAt)
            VALUES (@i1, @t, @s, @h1, 0, N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME()),
                   (@i2, @t, @s, @h2, 0, N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME()),
                   (@i3, @t, @s, @h3, 0, N'Pending', SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@t", t), ("@s", s), ("@h1", hosts[0]), ("@h2", hosts[1]), ("@h3", hosts[2]), ("@i1", ids[0]), ("@i2", ids[1]), ("@i3", ids[2]));
        Assert.Equal(0, hosts.Sum(h => ResolveHostAsync(h).Result.Count));
        foreach (var id in ids)
            await Routing.VerifySiteDomainAsync(sql, t, id);
        Assert.Equal(3, hosts.Sum(h => ResolveHostAsync(h).Result.Count));

        // One UPDATE deletes the first two and keeps the third; a second flips all three.
        await Db.ExecAsync(conn, "UPDATE web.SiteDomain SET IsDeleted = IIF(Hostname = @h3, 0, 1) WHERE SiteId = @s;", ("@s", s), ("@h3", hosts[2]));
        Assert.Empty(await ResolveHostAsync(hosts[0]));
        Assert.Empty(await ResolveHostAsync(hosts[1]));
        Assert.Single(await ResolveHostAsync(hosts[2]));
        // The first two lost their verification when deleted: undeleting them (and deleting the third) in one statement routes
        // nothing, and leaves all three unverified (ruling R18).
        await Db.ExecAsync(conn, "UPDATE web.SiteDomain SET IsDeleted = IIF(Hostname = @h3, 1, 0) WHERE SiteId = @s;", ("@s", s), ("@h3", hosts[2]));
        Assert.Equal(0, hosts.Sum(h => ResolveHostAsync(h).Result.Count));
        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(conn, "SELECT COUNT(*) FROM web.SiteDomain WHERE SiteId = @s AND VerifiedAt IS NOT NULL", ("@s", s))));
        await Routing.VerifySiteDomainAsync(sql, t, ids[0]);
        Assert.Single(await ResolveHostAsync(hosts[0]));

        await Db.ExecAsync(conn, "DELETE web.SiteDomain WHERE SiteId = @s", ("@s", s));
        Assert.Equal(0, hosts.Sum(h => ResolveHostAsync(h).Result.Count));
    }

    [Fact]
    public async Task App_role_cannot_select_hostname_route()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t, s, host, verified: true); // the trigger writes the route through ownership chaining

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var select = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM web.HostnameRoute"));
        Assert.Equal(229, select.Number);
        var insert = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn,
            "INSERT web.HostnameRoute (Hostname, TenantId, SiteId, SiteDomainId) VALUES (N'forged.test', @t, @t, @t)", ("@t", t)));
        Assert.Equal(229, insert.Number);
        var inbound = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM integration.InboundRoute"));
        Assert.Equal(229, inbound.Number);
    }

    [Fact]
    public async Task Resolve_site_by_hostname_works_without_tenant_context()
    {
        var (t, _, s) = await SiteAsync();
        var host = $"{Unique()}.example.test";
        await AddDomainAsync(t, s, host, verified: true);
        var row = Assert.Single(await ResolveHostAsync(host, tenant: null));
        Assert.Equal((t, s), (row.TenantId, row.SiteId));
        // Callers need not normalise: the proc lower-cases and trims.
        Assert.Single(await ResolveHostAsync("  " + host.ToUpperInvariant() + " ", tenant: null));
    }

    [Fact]
    public async Task Resolve_returns_nothing_for_unknown_host()
    {
        Assert.Empty(await ResolveHostAsync($"{Unique()}.nowhere.test"));
    }

    [Fact]
    public async Task Page_cannot_publish_another_pages_version()
    {
        var (t, _, s) = await SiteAsync();
        await using var db = As(t);
        var p1 = new Page { TenantId = t, SiteId = s, Slug = "home", Title = "Home", Kind = PageKind.Home };
        var p2 = new Page { TenantId = t, SiteId = s, Slug = "about", Title = "About", Kind = PageKind.About };
        db.AddRange(p1, p2);
        await db.SaveChangesAsync();
        var v1 = new PageVersion { TenantId = t, PageId = p1.Id, VersionNumber = 1, BlocksJson = "[]" };
        db.Add(v1);
        await db.SaveChangesAsync();

        p1.PublishedVersionId = v1.Id;
        await db.SaveChangesAsync();

        p2.PublishedVersionId = v1.Id;
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(ex).Number);

        await using var db2 = As(t);
        db2.Add(new PageVersion { TenantId = t, PageId = p1.Id, VersionNumber = 1, BlocksJson = "[]" });
        var dup = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(2601, Sql(dup).Number);
    }

    [Fact]
    public async Task Group_site_has_no_rooftop_and_links_rooftops_through_join()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Group " + Unique());
        var themeId = await ThemeAsync();
        await using var db = As(t);
        var site = new Site { TenantId = t, RooftopId = null, Name = "Group", Status = SiteStatus.Draft, ThemeId = themeId, DefaultLocale = "en-US" };
        db.Add(site);
        await db.SaveChangesAsync();
        db.Add(new SiteRooftop { TenantId = t, SiteId = site.Id, RooftopId = r });
        await db.SaveChangesAsync();
        db.Add(new SiteRooftop { TenantId = t, SiteId = site.Id, RooftopId = r });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task Form_submission_requires_consent_text()
    {
        var (t, _, s) = await SiteAsync();
        await using var db = As(t);
        var source = new LeadSource { TenantId = t, Name = "Website", Category = LeadSourceCategory.Internet };
        db.Add(source);
        await db.SaveChangesAsync();
        var form = new Form { TenantId = t, SiteId = s, Name = "Contact", Kind = FormKind.Contact, LeadType = LeadType.Sales, LeadSourceId = source.Id };
        db.Add(form);
        await db.SaveChangesAsync();

        db.Add(new FormSubmission { TenantId = t, SiteId = s, FormId = form.Id, PayloadJson = "{}", ConsentTextShown = "I agree to be contacted.", SubmittedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        await using var conn = await Db.OpenAsync(sql.AppConnectionString, t);
        var ex = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, """
            INSERT web.FormSubmission (Id, TenantId, SiteId, FormId, PayloadJson, ConsentTextShown, SubmittedAt, CreatedAt, UpdatedAt)
            VALUES (NEWID(), @t, @s, @f, N'{}', NULL, SYSUTCDATETIME(), SYSUTCDATETIME(), SYSUTCDATETIME());
            """, ("@t", t), ("@s", s), ("@f", form.Id)));
        Assert.Equal(515, ex.Number);
    }

    [Fact]
    public async Task Redirect_from_path_unique_per_site()
    {
        var (t, _, s) = await SiteAsync();
        await using var db = As(t);
        db.Add(new Redirect { TenantId = t, SiteId = s, FromPath = "/old", ToUrl = "/new", StatusCode = 301 });
        await db.SaveChangesAsync();
        await using var db2 = As(t);
        db2.Add(new Redirect { TenantId = t, SiteId = s, FromPath = "/old", ToUrl = "/other", StatusCode = 301 });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(2601, Sql(ex).Number);
    }

    // ---- integration ----

    /// <summary>Inbound addresses are platform-assigned (ruling R14): the app may only read them.</summary>
    private Task<Guid> AddInboundAsync(Guid tenant, Guid rooftop, InboundAddressKind kind, string address, string purpose = "SalesLeads")
        => Routing.AssignInboundAddressAsync(sql, tenant, rooftop, kind.ToString(), address, purpose);

    [Fact]
    public async Task Inbound_email_resolves_to_rooftop_without_tenant_context()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Inbound " + Unique());
        var address = $"leads-{Unique()}@mail.example.test";
        var a = await AddInboundAsync(t, r, InboundAddressKind.Email, address);

        var row = Assert.Single(await ResolveInboundAsync("Email", address, tenant: null));
        Assert.Equal((t, r, a), (row.TenantId, row.RooftopId, row.InboundAddressId));
        Assert.Single(await ResolveInboundAsync("Email", address.ToUpperInvariant(), tenant: null));
        Assert.Empty(await ResolveInboundAsync("Sms", address));
        Assert.Empty(await ResolveInboundAsync("Email", "nobody-" + address));

        await Routing.RetireInboundAddressAsync(sql, t, a);

        Assert.Empty(await ResolveInboundAsync("Email", address));
    }

    [Fact]
    public async Task Same_address_twice_throws()
    {
        var (t1, r1) = await TestData.SeedTenantAsync(sql, "A " + Unique());
        var (t2, r2) = await TestData.SeedTenantAsync(sql, "B " + Unique());
        var address = $"dup-{Unique()}@mail.example.test";
        var first = await AddInboundAsync(t1, r1, InboundAddressKind.Email, address);

        var ex = await Assert.ThrowsAsync<SqlException>(() => AddInboundAsync(t2, r2, InboundAddressKind.Email, address));
        Assert.Equal(2601, ex.Number);

        // The same text under another kind is a different address; a retired address can be reused.
        await AddInboundAsync(t2, r2, InboundAddressKind.Webhook, address);
        await Routing.RetireInboundAddressAsync(sql, t1, first);

        await AddInboundAsync(t2, r2, InboundAddressKind.Email, address);
        Assert.Equal(t2, Assert.Single(await ResolveInboundAsync("Email", address)).TenantId);
    }

    [Fact]
    public async Task Inbound_address_must_be_normalised()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Norm " + Unique());
        // The constraint holds for any writer (the assign procedure lower-cases, so prove it with a direct admin insert).
        await using var db = TenantScope.Create(sql, t, connectionString: sql.AdminConnectionString);
        db.Add(new InboundAddress { TenantId = t, RooftopId = r, Kind = InboundAddressKind.Email, Address = $"Leads-{Unique()}@Mail.Test", Purpose = "SalesLeads" });
        var upper = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        Assert.Equal(547, Sql(upper).Number);
        Assert.Contains("CK_InboundAddress_Address_Normalised", Sql(upper).Message);

        var sms = await Assert.ThrowsAsync<SqlException>(() => AddInboundAsync(t, r, InboundAddressKind.Sms, "555-0100"));
        Assert.Equal(547, sms.Number);
        Assert.Contains("CK_InboundAddress_Address_Normalised", sms.Message);

        await AddInboundAsync(t, r, InboundAddressKind.Sms, "+1555" + Random.Shared.Next(1000000, 9999999));
    }

    [Fact]
    public async Task External_reference_unique_per_external_id()
    {
        var (t, _) = await TestData.SeedTenantAsync(sql, "Ext " + Unique());
        var ext = Unique();
        await using var db = As(t);
        db.Add(new ExternalReference { TenantId = t, System = "Oem", ExternalType = "Dealer", ExternalId = ext, EntityType = "Rooftop", EntityId = Guid.NewGuid() });
        await db.SaveChangesAsync();
        await using var db2 = As(t);
        db2.Add(new ExternalReference { TenantId = t, System = "Oem", ExternalType = "Dealer", ExternalId = ext, EntityType = "Rooftop", EntityId = Guid.NewGuid() });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(2601, Sql(ex).Number);
    }

    // ---- conversion ----

    [Fact]
    public async Task Import_row_number_unique_per_batch()
    {
        var (t, r) = await TestData.SeedTenantAsync(sql, "Conv " + Unique());
        await using var db = As(t);
        var batch = new ImportBatch { TenantId = t, RooftopId = r, Kind = ImportBatchKind.Customers, Status = ImportBatchStatus.Uploaded, SourceSystem = "Legacy", FileName = "c.csv" };
        db.Add(batch);
        await db.SaveChangesAsync();
        db.Add(new ImportRow { TenantId = t, BatchId = batch.Id, RowNumber = 1, RawJson = "{}" });
        await db.SaveChangesAsync();
        db.Add(new ImportRow { TenantId = t, BatchId = batch.Id, RowNumber = 2, RawJson = "{}" });
        await db.SaveChangesAsync();

        await using var db2 = As(t);
        db2.Add(new ImportRow { TenantId = t, BatchId = batch.Id, RowNumber = 2, RawJson = "{}" });
        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => db2.SaveChangesAsync());
        Assert.Equal(2601, Sql(ex).Number);
    }
}
