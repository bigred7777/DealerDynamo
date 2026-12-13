using System.Net;
using System.Text.Json;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Seed;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 2: the read side of the dealer's People page, <c>GET /api/admin/people</c> [adminListPeople] and
/// <c>GET /api/admin/people/options</c> [adminGetPeopleOptions]. Administrators only (<c>tenant.admin</c> at every store), staff only with an
/// impersonation session (read); never another dealership's people. Dealerships here have the provisioned roles (ten templates) and two
/// stores; names and addresses are made up.
/// </summary>
[Collection("platform")]
public sealed class AdminPeopleTests(PlatformFixture platform) : IAsyncLifetime
{
    private const string ImpersonateHeader = "X-Impersonate-Tenant";
    private const string SessionHeader = "X-Impersonation-Session";
    private const string Forbidden = "https://dealer-platform/errors/forbidden";
    private static readonly string[] Paths = ["/api/admin/people", "/api/admin/people/options"];

    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    /// <summary>A dealership with its provisioned roles (by template code) and two stores: Main (named after the dealership) and "Annex".</summary>
    private sealed record Dealership(Guid TenantId, Guid Main, Guid Annex, IReadOnlyDictionary<string, Guid> Roles);

    private async Task<Dealership> DealershipAsync()
    {
        var (tenantId, main) = await TestData.SeedTenantAsync(Sql, "People " + Guid.NewGuid().ToString("N")[..10]);
        var annex = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = annex, TenantId = tenantId, Name = "Annex", DealerCode = "A-" + annex.ToString("N")[..8] });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
        var roles = await db.Set<Role>().AsNoTracking().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, r => r.Id);
        return new Dealership(tenantId, main, annex, roles);
    }

    private async Task AssignAsync(Guid tenantId, Guid userId, Guid roleId, params Guid[] rooftops)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = roleId });
        await db.SaveChangesAsync();
    }

    private async Task<SignedInUser> PersonAsync(Dealership d, string name, params (string Template, Guid[] Rooftops)[] roles)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: name);
        foreach (var (template, rooftops) in roles)
            await AssignAsync(d.TenantId, user.UserId, d.Roles[template], rooftops);
        return user;
    }

    private Task<SignedInUser> AdministratorAsync(Dealership d, string name = "Ada Admin") => PersonAsync(d, name, ("GroupAdmin", [d.Main, d.Annex]));

    private static async Task<JsonElement> GetAsync(HttpClient client, string path, HttpStatusCode expected = HttpStatusCode.OK, Guid? impersonate = null,
        string? session = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        if (session is not null)
            request.Headers.Add(SessionHeader, session);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"GET {path}: expected {(int)expected}, got {(int)response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string[] Names(JsonElement element) => element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    private static JsonElement Person(JsonElement list, Guid id) => list.EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id);

    /// <summary>A person's stores as "rooftop: role, role" lines, in the order returned.</summary>
    private static string[] Stores(JsonElement person) => person.GetProperty("stores").EnumerateArray()
        .Select(s => Store(s.GetProperty("rooftopId").GetGuid(), [.. s.GetProperty("roleIds").EnumerateArray().Select(r => r.GetGuid())])).ToArray();

    private static string Store(Guid rooftopId, params Guid[] roleIds) => $"{rooftopId}: {string.Join(", ", roleIds)}";

    // ---------------------------------------------------------------- the list

    [Fact]
    public async Task List_shows_every_person_of_the_dealership_with_state_administrator_and_roles_per_store()
    {
        var d = await DealershipAsync();
        var admin = await PersonAsync(d, "Ada Admin", ("GroupAdmin", [d.Main, d.Annex]), ("SalesManager", [d.Main]));

        // Invited, with an invitation; roles at both stores, one of them a custom role (no template) that the page never names.
        var (ivy, ivyEmail) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, $"ivy.{Guid.NewGuid():N}@example.com", "Ivy Example");
        await AssignAsync(d.TenantId, ivy, d.Roles["Salesperson"], d.Main, d.Annex);
        await AssignAsync(d.TenantId, ivy, d.Roles["BdcAgent"], d.Annex);
        await CrmLikeCustomRoleAsync(d.TenantId, ivy, d.Main);
        var before = DateTime.UtcNow;
        await TestSignIn.InviteAsync(Sql, d.TenantId, ivy);

        // Invitation withdrawn: Disabled and never linked, with a link left over that is not shown.
        var (wes, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Wes Example");
        await TestSignIn.InviteAsync(Sql, d.TenantId, wes);
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, wes, UserStatus.Disabled);

        // Deactivated after accepting; an Invited person with no invitation row; an administrator at only one store.
        var dee = await PersonAsync(d, "Dee Example", ("Technician", [d.Annex]));
        await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, dee.UserId, UserStatus.Disabled);
        var (noLink, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Nia Example");
        var pat = await PersonAsync(d, "Pat Partial", ("GroupAdmin", [d.Main]), ("Technician", [d.Annex]));

        // Another dealership's people never appear.
        var other = await DealershipAsync();
        var (stranger, _) = await TestSignIn.CreateInvitedUserAsync(Sql, other.TenantId, displayName: "Abe Stranger");

        var list = await GetAsync(admin.Client, "/api/admin/people");
        Assert.Equal(JsonValueKind.Array, list.ValueKind);
        // By name, then id: the web groups them by state.
        Assert.Equal(["Ada Admin", "Dee Example", "Ivy Example", "Nia Example", "Pat Partial", "Wes Example"],
            list.EnumerateArray().Select(p => p.GetProperty("displayName").GetString()!).ToArray());
        Assert.DoesNotContain(list.EnumerateArray(), p => p.GetProperty("id").GetGuid() == stranger);
        Assert.All(list.EnumerateArray(), p =>
        {
            Assert.Equal(["displayName", "email", "id", "invitationExpiresAt", "invitationWithdrawn", "isAdministrator", "isYou", "state", "stores"], Names(p));
            Assert.All(p.GetProperty("stores").EnumerateArray(), s => Assert.Equal(["roleIds", "rooftopId"], Names(s)));
        });

        var me = Person(list, admin.UserId);
        Assert.Equal(("Active", true, true, admin.Email), (me.GetProperty("state").GetString(), me.GetProperty("isAdministrator").GetBoolean(),
            me.GetProperty("isYou").GetBoolean(), me.GetProperty("email").GetString()));
        Assert.Equal(JsonValueKind.Null, me.GetProperty("invitationExpiresAt").ValueKind);
        Assert.False(me.GetProperty("invitationWithdrawn").GetBoolean());
        // Group Admin is the Administrator switch, never a role in the per-store list.
        Assert.Equal([Store(d.Main, d.Roles["SalesManager"])], Stores(me));

        var invited = Person(list, ivy);
        Assert.Equal(("Invited", false, false, ivyEmail), (invited.GetProperty("state").GetString(), invited.GetProperty("isAdministrator").GetBoolean(),
            invited.GetProperty("isYou").GetBoolean(), invited.GetProperty("email").GetString()));
        Assert.InRange(invited.GetProperty("invitationExpiresAt").GetDateTime().ToUniversalTime(), before.AddDays(7).AddMinutes(-5),
            DateTime.UtcNow.AddDays(7).AddMinutes(5));
        Assert.False(invited.GetProperty("invitationWithdrawn").GetBoolean());
        // Stores by name (Annex first), roles in template order; the custom role is left out.
        Assert.Equal([Store(d.Annex, d.Roles["Salesperson"], d.Roles["BdcAgent"]), Store(d.Main, d.Roles["Salesperson"])], Stores(invited));

        var withdrawn = Person(list, wes);
        Assert.Equal(("Deactivated", true), (withdrawn.GetProperty("state").GetString(), withdrawn.GetProperty("invitationWithdrawn").GetBoolean()));
        Assert.Equal(JsonValueKind.Null, withdrawn.GetProperty("invitationExpiresAt").ValueKind);
        Assert.Empty(Stores(withdrawn));

        var deactivated = Person(list, dee.UserId);
        Assert.Equal(("Deactivated", false), (deactivated.GetProperty("state").GetString(), deactivated.GetProperty("invitationWithdrawn").GetBoolean()));
        Assert.Equal([Store(d.Annex, d.Roles["Technician"])], Stores(deactivated));

        var nia = Person(list, noLink);
        Assert.Equal("Invited", nia.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, nia.GetProperty("invitationExpiresAt").ValueKind);

        // Group Admin at one store of two is not an administrator; the store where it is their only role is not listed.
        var partial = Person(list, pat.UserId);
        Assert.False(partial.GetProperty("isAdministrator").GetBoolean());
        Assert.Equal([Store(d.Annex, d.Roles["Technician"])], Stores(partial));
    }

    [Fact]
    public async Task An_expired_invitation_still_shows_when_it_expired()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var (ivy, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Ivy Example");
        await TestSignIn.InviteAsync(Sql, d.TenantId, ivy);
        var expired = new DateTime(2026, 12, 1, 9, 30, 0, DateTimeKind.Utc);
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Invite SET ExpiresAt = @at WHERE UserId = @u", ("@at", expired), ("@u", ivy));

        var person = Person(await GetAsync(admin.Client, "/api/admin/people"), ivy);
        Assert.Equal(expired, person.GetProperty("invitationExpiresAt").GetDateTime().ToUniversalTime());
        Assert.Equal("Invited", person.GetProperty("state").GetString());
    }

    /// <summary>A role made outside the templates (as the CRM tests' grants do), assigned at <paramref name="rooftop"/>.</summary>
    private async Task CrmLikeCustomRoleAsync(Guid tenantId, Guid userId, Guid rooftop)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "Custom " + Guid.NewGuid().ToString("N")[..8] };
        db.Add(role);
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- options

    [Fact]
    public async Task Options_list_every_store_and_the_nine_assignable_roles_with_descriptions()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        await CrmLikeCustomRoleAsync(d.TenantId, admin.UserId, d.Main);
        var other = await DealershipAsync();

        var options = await GetAsync(admin.Client, "/api/admin/people/options");
        Assert.Equal(["roles", "stores"], Names(options));

        var stores = options.GetProperty("stores").EnumerateArray().ToList();
        Assert.All(stores, s => Assert.Equal(["id", "name"], Names(s)));
        Assert.Equal([d.Annex, d.Main], stores.Select(s => s.GetProperty("id").GetGuid()));
        Assert.Equal("Annex", stores[0].GetProperty("name").GetString());
        Assert.DoesNotContain(stores, s => s.GetProperty("id").GetGuid() == other.Main);

        var roles = options.GetProperty("roles").EnumerateArray().ToList();
        Assert.All(roles, r => Assert.Equal(["description", "id", "name"], Names(r)));
        var expected = ReferenceData.RoleTemplates.Where(t => t.Code != "GroupAdmin").ToList();
        Assert.Equal(9, roles.Count);
        Assert.Equal(expected.Select(t => d.Roles[t.Code]), roles.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal(expected.Select(t => t.Name), roles.Select(r => r.GetProperty("name").GetString()!));
        Assert.Equal(expected.Select(t => PeopleRoles.Descriptions[t.Code]), roles.Select(r => r.GetProperty("description").GetString()!));
        Assert.DoesNotContain(roles, r => r.GetProperty("name").GetString() == "Group Admin");
    }

    // ---------------------------------------------------------------- who may read

    [Fact]
    public async Task Someone_who_is_not_an_administrator_everywhere_is_refused()
    {
        var d = await DealershipAsync();
        var manager = await PersonAsync(d, "Max Manager", ("GeneralManager", [d.Main, d.Annex]));
        var partial = await PersonAsync(d, "Pat Partial", ("GroupAdmin", [d.Main]));

        foreach (var path in Paths)
        {
            Assert.Equal(Forbidden, (await GetAsync(manager.Client, path, HttpStatusCode.Forbidden)).GetProperty("type").GetString());
            await GetAsync(partial.Client, path, HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Staff_viewing_as_the_dealer_may_read_with_a_session_and_are_never_you()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        // The bare header (no session) carries no tenant.admin.
        foreach (var path in Paths)
            await GetAsync(op.Client, path, HttpStatusCode.Forbidden, impersonate: d.TenantId);

        var session = (await ImpersonationTestSessions.StartSessionAsync(op, d.TenantId)).SessionId.ToString("D");
        var list = await GetAsync(op.Client, "/api/admin/people", impersonate: d.TenantId, session: session);
        var person = Assert.Single(list.EnumerateArray().ToList());
        Assert.Equal(admin.UserId, person.GetProperty("id").GetGuid());
        Assert.False(person.GetProperty("isYou").GetBoolean());
        Assert.True(person.GetProperty("isAdministrator").GetBoolean());
        var options = await GetAsync(op.Client, "/api/admin/people/options", impersonate: d.TenantId, session: session);
        Assert.Equal(9, options.GetProperty("roles").GetArrayLength());
    }
}
