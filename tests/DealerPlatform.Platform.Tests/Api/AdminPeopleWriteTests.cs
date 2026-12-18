using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Authorization;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Caching;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ConnectionMultiplexer = StackExchange.Redis.ConnectionMultiplexer;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 3: the write side of the dealer's People page. <c>POST /api/admin/people</c> [adminInvitePerson],
/// <c>PUT /{id}</c> [adminUpdatePerson], <c>POST /{id}/invitation</c> [adminSendInvitation], <c>POST /{id}/deactivate</c>
/// [adminDeactivatePerson], <c>POST /{id}/reactivate</c> [adminReactivatePerson]: validation, the two guards (and the re-check of the caller
/// under the dealership's lock), the hourly invitation limit, email failure, withdrawing and inviting again, audit and History, view-as.
/// Dealerships have the provisioned roles and two stores; names and addresses are made up.
/// </summary>
[Collection("platform")]
public sealed class AdminPeopleWriteTests : IAsyncLifetime
{
    private const string ImpersonateHeader = "X-Impersonate-Tenant";
    private const string SessionHeader = "X-Impersonation-Session";
    private const string Errors = "https://dealer-platform/errors/";
    private const string ValidationFailed = Errors + "validation-failed";
    private const string Forbidden = Errors + "forbidden";

    private readonly PlatformFixture _platform;
    private readonly SwitchableEmailSender _emails;
    private readonly ApiFactory _api;

    public AdminPeopleWriteTests(PlatformFixture platform)
    {
        _platform = platform;
        // The lambda runs when the host is built (first client), after _emails is set.
        _api = new ApiFactory(platform) { ConfigureServices = services => services.AddSingleton<IAccountEmailSender>(_emails!) };
        _emails = new SwitchableEmailSender(_api.Emails);
    }

    private SqlServerFixture Sql => _platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    // ---------------------------------------------------------------- set-up

    /// <summary>Sends to the capturing sender, or fails as the production sender does when the provider is down.</summary>
    private sealed class SwitchableEmailSender(CapturingAccountEmailSender inner) : IAccountEmailSender
    {
        public volatile bool Fail;

        /// <summary>When set, a send signals <see cref="Hanging"/> and waits for this to complete (a provider that does not answer).</summary>
        public volatile TaskCompletionSource? Hang;

        public readonly TaskCompletionSource Hanging = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Every email that failed, recorded before the failure: its link holds a token that must not leak either.</summary>
        public readonly System.Collections.Concurrent.ConcurrentQueue<AccountEmail> Failed = new();

        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            if (Hang is { } hang)
            {
                Hanging.TrySetResult();
                await hang.Task;
            }
            if (Fail)
            {
                Failed.Enqueue(email);
                throw new AccountEmailSendException("timeout");
            }
            await inner.SendAsync(email, ct);
        }
    }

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

    private static string NewAddress(string who) => $"{who}.{Guid.NewGuid():N}@example.com";

    private static object Assignment(Guid rooftopId, params Guid[] roleIds) => new { rooftopId, roleIds };

    private static object InviteBody(string email, string displayName = "Ivy Example", bool administrator = false, params object[] assignments) =>
        new { email, displayName, administrator, assignments };

    private static object UpdateBody(string displayName, bool administrator, params object[] assignments) => new { displayName, administrator, assignments };

    private sealed record Answer(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)
    {
        public string? Type => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;

        public string[] ErrorFields => Body.TryGetProperty("errors", out var e) ? [.. e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)] : [];
    }

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, Guid? impersonate = null,
        string? session = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null || method != HttpMethod.Get)
            request.Content = JsonContent.Create(body ?? new { });
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        if (session is not null)
            request.Headers.Add(SessionHeader, session);
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response);
    }

    private static async Task<Answer> ExpectAsync(HttpStatusCode expected, Task<Answer> call, string? type = null)
    {
        var answer = await call;
        Assert.True(expected == answer.Status, $"expected {(int)expected}, got {(int)answer.Status}: {answer.Body}");
        if (type is not null)
            Assert.Equal(Errors + type, answer.Type);
        return answer;
    }

    private static Task<Answer> InviteAsync(HttpClient client, object body) => SendAsync(client, HttpMethod.Post, "/api/admin/people", body);

    private static Task<Answer> UpdateAsync(HttpClient client, Guid id, object body) => SendAsync(client, HttpMethod.Put, $"/api/admin/people/{id}", body);

    private static Task<Answer> SendInvitationAsync(HttpClient client, Guid id) => SendAsync(client, HttpMethod.Post, $"/api/admin/people/{id}/invitation");

    private static Task<Answer> DeactivateAsync(HttpClient client, Guid id) => SendAsync(client, HttpMethod.Post, $"/api/admin/people/{id}/deactivate");

    private static Task<Answer> ReactivateAsync(HttpClient client, Guid id) => SendAsync(client, HttpMethod.Post, $"/api/admin/people/{id}/reactivate");

    private static async Task<JsonElement> PersonAsync(HttpClient client, Guid id)
    {
        var list = await ExpectAsync(HttpStatusCode.OK, SendAsync(client, HttpMethod.Get, "/api/admin/people"));
        return list.Body.EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id);
    }

    private static string[] Stores(JsonElement person) => person.GetProperty("stores").EnumerateArray()
        .Select(s => Store(s.GetProperty("rooftopId").GetGuid(), [.. s.GetProperty("roleIds").EnumerateArray().Select(r => r.GetGuid())])).ToArray();

    private static string Store(Guid rooftopId, params Guid[] roleIds) => $"{rooftopId}: {string.Join(", ", roleIds)}";

    private static string TokenOf(string? link) => QueryHelpers.ParseQuery(new Uri(link!).Query)["token"].ToString();

    private async Task<User?> UserAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId);
    }

    /// <summary>The person's name and address as the application reads them (the people directory; the plain columns are not read).</summary>
    private async Task<DealerPlatform.Security.People.Person?> PersonOfAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await TestPeople.Directory(Sql).PersonOfAsync(db, userId, default);
    }

    private async Task<string?> NameOfAsync(Guid tenantId, Guid userId) => (await PersonOfAsync(tenantId, userId))?.DisplayName;

    private async Task<int> UserCountAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().CountAsync();
    }

    /// <summary>Every (rooftop, role) assignment of the person, as "rooftop/role" in a stable order.</summary>
    private async Task<string[]> AssignmentsAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var rows = await db.Set<UserRooftopRole>().AsNoTracking().Where(a => a.UserId == userId).Select(a => new { a.RooftopId, a.RoleId }).ToListAsync();
        return [.. rows.Select(r => $"{r.RooftopId}/{r.RoleId}").Order(StringComparer.Ordinal)];
    }

    private static string[] Expected(params (Guid Rooftop, Guid Role)[] pairs) => [.. pairs.Select(p => $"{p.Rooftop}/{p.Role}").Order(StringComparer.Ordinal)];

    private sealed record AuditRow(string EntityType, Guid EntityId, string Action, string? BeforeJson, string? AfterJson, Guid? UserId);

    private async Task<List<AuditRow>> AuditAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<AuditLog>().AsNoTracking().OrderBy(a => a.At).ThenBy(a => a.CreatedAt)
            .Select(a => new AuditRow(a.EntityType, a.EntityId, a.Action, a.BeforeJson, a.AfterJson, a.UserId)).ToListAsync();
    }

    private async Task<string[]> PeopleActionsAsync(Guid tenantId) =>
        [.. (await AuditAsync(tenantId)).Where(a => a.Action.StartsWith("People:", StringComparison.Ordinal)).Select(a => a.Action)];

    /// <summary>Removes Group Admin from <paramref name="userId"/> behind the API's back: its cached permissions still pass the gate.</summary>
    private async Task DemoteBySqlAsync(Dealership d, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, d.TenantId);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE platform.UserRooftopRole WHERE TenantId = {d.TenantId} AND UserId = {userId} AND RoleId = {d.Roles["GroupAdmin"]}");
    }

    private async Task<Guid> InvitedAsync(HttpClient admin, Dealership d, string? email = null, string name = "Ivy Example", bool administrator = false)
    {
        var answer = await ExpectAsync(HttpStatusCode.Created,
            InviteAsync(admin, InviteBody(email ?? NewAddress("ivy"), name, administrator, Assignment(d.Main, d.Roles["Salesperson"]))));
        return answer.Body.GetProperty("person").GetProperty("id").GetGuid();
    }

    // ---------------------------------------------------------------- invite

    [Fact]
    public async Task Invite_creates_an_invited_person_with_their_roles_and_emails_a_seven_day_link()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("Ivy.Mixed");
        var before = DateTime.UtcNow;

        var answer = await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody("  " + address + " ", "  Ivy Example  ", false,
            Assignment(d.Main, d.Roles["Salesperson"], d.Roles["BdcAgent"], d.Roles["Salesperson"]), Assignment(d.Annex, d.Roles["Technician"]))));

        Assert.Null(answer.Response.Headers.Location);
        Assert.Equal(["invitationSent", "person"], answer.Body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.True(answer.Body.GetProperty("invitationSent").GetBoolean());
        var person = answer.Body.GetProperty("person");
        var id = person.GetProperty("id").GetGuid();
        Assert.Equal(("Ivy Example", address, "Invited", false, false, false),
            (person.GetProperty("displayName").GetString(), person.GetProperty("email").GetString(), person.GetProperty("state").GetString(),
             person.GetProperty("isYou").GetBoolean(), person.GetProperty("isAdministrator").GetBoolean(), person.GetProperty("invitationWithdrawn").GetBoolean()));
        var expires = person.GetProperty("invitationExpiresAt").GetDateTime().ToUniversalTime();
        Assert.InRange(expires, before.AddDays(7).AddMinutes(-1), DateTime.UtcNow.AddDays(7).AddMinutes(1));
        // Stores by name (Annex first), roles in template order, duplicates once.
        Assert.Equal([Store(d.Annex, d.Roles["Technician"]), Store(d.Main, d.Roles["Salesperson"], d.Roles["BdcAgent"])], Stores(person));

        var stored = await UserAsync(d.TenantId, id);
        var read = await PersonOfAsync(d.TenantId, id);
        Assert.Equal((address, "Ivy Example", UserStatus.Invited, (string?)null, admin.UserId),
            (read!.Email, read.DisplayName, stored!.Status, stored.IdentityProviderSubject, stored.CreatedBy));
        var email = await _api.Emails.WaitForAsync(AccountEmailKind.Invite, address);
        var token = TokenOf(email.Link);
        Assert.Equal(43, token.Length);
        // The token never leaves except in the email: not in the answer, the audit trail or the logs.
        Assert.DoesNotContain(token, answer.Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(await AuditAsync(d.TenantId), a => (a.AfterJson ?? "").Contains(token, StringComparison.Ordinal));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(token, StringComparison.Ordinal));
        Assert.Equal(["People:Invited"], await PeopleActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task An_administrator_may_be_invited_with_no_roles_and_gets_group_admin_at_every_store()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);

        var answer = await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(NewAddress("ann"), "Ann Admin", true)));
        var person = answer.Body.GetProperty("person");
        Assert.True(person.GetProperty("isAdministrator").GetBoolean());
        Assert.Empty(Stores(person));
        var id = person.GetProperty("id").GetGuid();
        Assert.Equal(Expected((d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])), await AssignmentsAsync(d.TenantId, id));
        // History says the invitation made an administrator.
        var invited = (await ExpectAsync(HttpStatusCode.OK, SendAsync(admin.Client, HttpMethod.Get, "/api/admin/history"))).Body.EnumerateArray()
            .Single(r => r.GetProperty("action").GetString() == "People:Invited").GetProperty("person");
        Assert.Equal((id, true), (invited.GetProperty("personId").GetGuid(), invited.GetProperty("administrator").GetBoolean()));
    }

    [Fact]
    public async Task An_accepted_invitation_yields_an_active_person_with_exactly_the_assigned_roles()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("max");
        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(address, "Max Example", false,
            Assignment(d.Main, d.Roles["SalesManager"]), Assignment(d.Annex, d.Roles["Salesperson"]))))).Body.GetProperty("person").GetProperty("id").GetGuid();

        var link = (await _api.Emails.WaitForAsync(AccountEmailKind.Invite, address)).Link;
        await TestSignIn.AcceptInviteAsync(_api.NewClient(), TokenOf(link));

        var person = await PersonAsync(admin.Client, id);
        Assert.Equal("Active", person.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, person.GetProperty("invitationExpiresAt").ValueKind);
        Assert.Equal(Expected((d.Main, d.Roles["SalesManager"]), (d.Annex, d.Roles["Salesperson"])), await AssignmentsAsync(d.TenantId, id));
    }

    [Fact]
    public async Task Bad_invitations_are_refused_with_the_field_and_nothing_is_created()
    {
        var d = await DealershipAsync();
        var other = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sales = Assignment(d.Main, d.Roles["Salesperson"]);
        var tooLong = new string('a', 254 - "@example.com".Length + 1) + "@example.com";
        var cases = new (object Body, string Field)[]
        {
            (InviteBody("", "Ivy", false, sales), "email"),
            (InviteBody("   ", "Ivy", false, sales), "email"),
            (new { displayName = "Ivy", administrator = false, assignments = new[] { sales } }, "email"),
            (InviteBody("not-an-address", "Ivy", false, sales), "email"),
            (InviteBody("ivy example@example.com", "Ivy", false, sales), "email"),
            (InviteBody("Ivy <ivy@example.com>", "Ivy", false, sales), "email"),
            (InviteBody(tooLong, "Ivy", false, sales), "email"),
            // 254 bytes is the limit, not characters: an accented address counts two bytes for each accented letter.
            (InviteBody(new string('é', 122) + "@example.com", "Ivy", false, sales), "email"),
            (InviteBody(NewAddress("ivy"), "", false, sales), "displayName"),
            (InviteBody(NewAddress("ivy"), "   ", false, sales), "displayName"),
            (InviteBody(NewAddress("ivy"), new string('n', 101), false, sales), "displayName"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(Guid.NewGuid(), d.Roles["Salesperson"])), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(other.Main, other.Roles["Salesperson"])), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(d.Main, Guid.NewGuid())), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(d.Main, other.Roles["Salesperson"])), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(d.Main, d.Roles["GroupAdmin"])), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, sales, Assignment(d.Main, d.Roles["Technician"])), "assignments"),
            // U3: Administrator or at least one role somewhere; a store with no roles adds nothing.
            (InviteBody(NewAddress("ivy"), "Ivy", false), "assignments"),
            (InviteBody(NewAddress("ivy"), "Ivy", false, Assignment(d.Main), Assignment(d.Annex)), "assignments"),
        };
        var people = await UserCountAsync(d.TenantId);
        var sent = _api.Emails.Sent.Count;

        foreach (var (body, field) in cases)
        {
            var answer = await ExpectAsync(HttpStatusCode.BadRequest, InviteAsync(admin.Client, body), "validation-failed");
            Assert.True(answer.ErrorFields.Contains(field), $"{JsonSerializer.Serialize(body)}: {answer.Body}");
        }

        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Equal(sent, _api.Emails.Sent.Count);
        Assert.Empty(await PeopleActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task The_longest_address_and_name_are_accepted()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var local = Guid.NewGuid().ToString("N");
        var address = local + new string('a', 254 - local.Length - "@example.com".Length) + "@example.com";
        Assert.Equal(254, Encoding.UTF8.GetByteCount(address));
        var name = new string('N', 100);

        var person = (await ExpectAsync(HttpStatusCode.Created,
            InviteAsync(admin.Client, InviteBody(address, " " + name + " ", false, Assignment(d.Main, d.Roles["Office"]))))).Body.GetProperty("person");
        Assert.Equal((address, name), (person.GetProperty("email").GetString(), person.GetProperty("displayName").GetString()));
    }

    [Fact]
    public async Task An_address_already_used_in_the_dealership_is_refused_whatever_its_case_or_spaces()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("dee");
        var dee = await InvitedAsync(admin.Client, d, address, "Dee Example");
        var other = await DealershipAsync();
        var otherAdmin = await AdministratorAsync(other);
        var people = await UserCountAsync(d.TenantId);
        var sent = _api.Emails.Sent.Count;

        foreach (var variant in new[] { address, address.ToUpperInvariant(), "  " + address + "  ", "\t" + address.ToUpperInvariant() })
        {
            var answer = await ExpectAsync(HttpStatusCode.Conflict,
                InviteAsync(admin.Client, InviteBody(variant, "Someone Else", false, Assignment(d.Main, d.Roles["Salesperson"]))), "person-address-in-use");
            Assert.Equal(dee, answer.Body.GetProperty("personId").GetGuid());
        }
        // The address of the dealership's administrator (who joined) too.
        Assert.Equal(admin.UserId, (await ExpectAsync(HttpStatusCode.Conflict,
            InviteAsync(admin.Client, InviteBody(admin.Email.ToUpperInvariant(), "Ada Again", true)), "person-address-in-use")).Body.GetProperty("personId").GetGuid());

        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Equal(sent, _api.Emails.Sent.Count);
        // Another dealership may invite the same address: nothing is said about other dealerships.
        await InvitedAsync(otherAdmin.Client, other, address, "Dee Elsewhere");
    }

    [Fact]
    public async Task A_failed_email_leaves_the_person_invited_and_send_again_works_and_voids_the_first_link()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("fay");
        Guid id;
        _emails.Fail = true;
        try
        {
            var answer = await ExpectAsync(HttpStatusCode.Created,
                InviteAsync(admin.Client, InviteBody(address, "Fay Example", false, Assignment(d.Main, d.Roles["Salesperson"]))));
            Assert.False(answer.Body.GetProperty("invitationSent").GetBoolean());
            id = answer.Body.GetProperty("person").GetProperty("id").GetGuid();
            Assert.Equal("Invited", answer.Body.GetProperty("person").GetProperty("state").GetString());

            // Send again while the provider is still down: 502, the new invitation stands.
            await ExpectAsync(HttpStatusCode.BadGateway, SendInvitationAsync(admin.Client, id), "invite-email-failed");
        }
        finally
        {
            _emails.Fail = false;
        }
        Assert.Equal(UserStatus.Invited, (await UserAsync(d.TenantId, id))!.Status);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase));

        // Send again twice: only the latest link works.
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        var first = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        var second = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        Assert.NotEqual(first, second);

        var invitee = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(invitee);
        await ExpectAsync(HttpStatusCode.BadRequest,
            SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token = first, password = TestSignIn.Password }), "invalid-invite");
        await TestSignIn.AcceptInviteAsync(invitee, second);
        Assert.Equal(UserStatus.Active, (await UserAsync(d.TenantId, id))!.Status);
        Assert.Equal(["People:Invited", "People:InvitationSent", "People:InvitationSent", "People:InvitationSent"], await PeopleActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task Invitation_emails_leave_only_after_their_change_is_committed()
    {
        // The Task 2 review: the sender looks, on its own connection, at what is committed when it is called.
        InvitationCommitProbe? probe = null;
        await using var api = new ApiFactory(_platform) { ConfigureServices = s => s.AddSingleton<IAccountEmailSender>(_ => probe!) };
        probe = new InvitationCommitProbe(Sql, api.Emails);
        var d = await DealershipAsync();
        var admin = await TestSignIn.CreateAsync(Sql, api.NewClient, d.TenantId, api.Time, displayName: "Ada Admin");
        await AssignAsync(d.TenantId, admin.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
        var address = NewAddress("cal");

        var id = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(address, "Cal Example", false,
            Assignment(d.Main, d.Roles["Salesperson"]))))).Body.GetProperty("person").GetProperty("id").GetGuid();
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));

        var seen = probe.Seen.Where(o => string.Equals(o.To, address, StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(3, seen.Count);
        Assert.All(seen, o => Assert.True(o.InvitationCommitted, "An invitation was emailed before its row was committed."));
        Assert.Equal(["People:Invited"], seen[0].CommittedActions);
        Assert.Equal(["People:InvitationSent", "People:Invited"], seen[1].CommittedActions.Order(StringComparer.Ordinal));
        Assert.Equal(["People:InvitationSent", "People:InvitationWithdrawn", "People:Invited", "People:InvitedAgain"],
            seen[2].CommittedActions.Order(StringComparer.Ordinal));
    }

    // ---------------------------------------------------------------- send again, withdraw, invite again

    [Fact]
    public async Task A_person_who_joined_cannot_be_sent_an_invitation_and_unknown_ids_are_not_found()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var joined = await PersonAsync(d, "Jo Joined", ("Salesperson", [d.Main]));
        var other = await DealershipAsync();
        var stranger = await InvitedAsync((await AdministratorAsync(other)).Client, other);

        await ExpectAsync(HttpStatusCode.Conflict, SendInvitationAsync(admin.Client, joined.UserId), "person-not-invitable");
        await ExpectAsync(HttpStatusCode.Conflict, SendInvitationAsync(admin.Client, admin.UserId), "person-not-invitable");
        // Deactivated after joining: reactivate them instead.
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, joined.UserId));
        await ExpectAsync(HttpStatusCode.Conflict, SendInvitationAsync(admin.Client, joined.UserId), "person-not-invitable");

        foreach (var id in new[] { Guid.NewGuid(), stranger })
        {
            await ExpectAsync(HttpStatusCode.NotFound, SendInvitationAsync(admin.Client, id), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, DeactivateAsync(admin.Client, id), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, ReactivateAsync(admin.Client, id), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, UpdateAsync(admin.Client, id, UpdateBody("Abe", true)), "not-found");
        }
        Assert.Equal(UserStatus.Invited, (await UserAsync(other.TenantId, stranger))!.Status);
    }

    [Fact]
    public async Task Withdrawing_voids_the_link_and_inviting_again_sends_a_new_one()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("wes");
        var id = await InvitedAsync(admin.Client, d, address, "Wes Example");
        var withdrawn = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));

        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));
        var person = await PersonAsync(admin.Client, id);
        Assert.Equal(("Deactivated", true), (person.GetProperty("state").GetString(), person.GetProperty("invitationWithdrawn").GetBoolean()));
        var invitee = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(invitee);
        await ExpectAsync(HttpStatusCode.BadRequest,
            SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token = withdrawn, password = TestSignIn.Password }), "invalid-invite");
        // A withdrawn invitation is not reactivated: the person never joined.
        await ExpectAsync(HttpStatusCode.Conflict, ReactivateAsync(admin.Client, id), "person-not-joined");
        // Withdrawing again changes nothing.
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));

        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        person = await PersonAsync(admin.Client, id);
        Assert.Equal(("Invited", false), (person.GetProperty("state").GetString(), person.GetProperty("invitationWithdrawn").GetBoolean()));
        Assert.NotEqual(JsonValueKind.Null, person.GetProperty("invitationExpiresAt").ValueKind);
        var fresh = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        Assert.NotEqual(withdrawn, fresh);
        await ExpectAsync(HttpStatusCode.BadRequest,
            SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token = withdrawn, password = TestSignIn.Password }), "invalid-invite");
        // An Invited person is not reactivated either.
        await ExpectAsync(HttpStatusCode.Conflict, ReactivateAsync(admin.Client, id), "person-not-joined");
        await TestSignIn.AcceptInviteAsync(invitee, fresh);
        Assert.Equal(UserStatus.Active, (await UserAsync(d.TenantId, id))!.Status);

        Assert.Equal(["People:Invited", "People:InvitationWithdrawn", "People:InvitedAgain"], await PeopleActionsAsync(d.TenantId));
    }

    // ---------------------------------------------------------------- deactivate, reactivate

    [Fact]
    public async Task A_deactivated_person_is_refused_at_once_and_reactivating_restores_them_with_the_same_roles()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]), ("BdcAgent", [d.Annex]));
        var roles = await AssignmentsAsync(d.TenantId, sam.UserId);
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/me")).StatusCode);

        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, sam.UserId));
        Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, sam.UserId))!.Status);
        // The status cache was evicted after the commit: the next request is refused, not within a minute.
        Assert.Equal(HttpStatusCode.Forbidden, (await sam.Client.GetAsync("/api/me")).StatusCode);
        var person = await PersonAsync(admin.Client, sam.UserId);
        Assert.Equal(("Deactivated", false), (person.GetProperty("state").GetString(), person.GetProperty("invitationWithdrawn").GetBoolean()));
        // Deactivating again changes nothing and records nothing.
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, sam.UserId));

        await ExpectAsync(HttpStatusCode.NoContent, ReactivateAsync(admin.Client, sam.UserId));
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/me")).StatusCode);
        Assert.Equal(roles, await AssignmentsAsync(d.TenantId, sam.UserId));
        await ExpectAsync(HttpStatusCode.NoContent, ReactivateAsync(admin.Client, sam.UserId));

        Assert.Equal(["People:Deactivated", "People:Reactivated"], await PeopleActionsAsync(d.TenantId));
    }

    // ---------------------------------------------------------------- edit

    [Fact]
    public async Task Edit_changes_name_roles_and_administrator_and_answers_the_person()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        await CustomRoleAsync(d.TenantId, sam.UserId, d.Annex);
        var custom = await AssignmentsAsync(d.TenantId, sam.UserId);

        var answer = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId,
            UpdateBody("  Samuel Sales ", true, Assignment(d.Main, d.Roles["SalesManager"], d.Roles["Salesperson"]), Assignment(d.Annex, d.Roles["Office"]))));
        Assert.Equal(["displayName", "email", "id", "invitationExpiresAt", "invitationWithdrawn", "isAdministrator", "isYou", "state", "stores"],
            answer.Body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(("Samuel Sales", true, "Active"), (answer.Body.GetProperty("displayName").GetString(),
            answer.Body.GetProperty("isAdministrator").GetBoolean(), answer.Body.GetProperty("state").GetString()));
        Assert.Equal([Store(d.Annex, d.Roles["Office"]), Store(d.Main, d.Roles["Salesperson"], d.Roles["SalesManager"])], Stores(answer.Body));
        var customOnly = custom.Where(a => !a.EndsWith(d.Roles["Salesperson"].ToString(), StringComparison.Ordinal)).ToArray();
        // The custom role (no template, never shown) is kept as it was.
        Assert.Equal(Expected((d.Main, d.Roles["SalesManager"]), (d.Main, d.Roles["Salesperson"]), (d.Annex, d.Roles["Office"]),
                (d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])).Concat(customOnly).Order(StringComparer.Ordinal),
            await AssignmentsAsync(d.TenantId, sam.UserId));
        // One row per kind of change; the rows of one request may share a timestamp, so their order is not compared.
        Assert.Equal(["People:MadeAdministrator", "People:NameChanged", "People:RolesChanged"], (await PeopleActionsAsync(d.TenantId)).Order(StringComparer.Ordinal));

        // The same body again: nothing changes, nothing is recorded.
        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId,
            UpdateBody("Samuel Sales", true, Assignment(d.Main, d.Roles["SalesManager"], d.Roles["Salesperson"]), Assignment(d.Annex, d.Roles["Office"]))));
        Assert.Equal(3, (await PeopleActionsAsync(d.TenantId)).Length);

        // Administrator off, roles at the Annex only.
        answer = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId, UpdateBody("Samuel Sales", false, Assignment(d.Annex, d.Roles["Office"]))));
        Assert.False(answer.Body.GetProperty("isAdministrator").GetBoolean());
        Assert.Equal(Expected((d.Annex, d.Roles["Office"])).Concat(customOnly).Order(StringComparer.Ordinal), await AssignmentsAsync(d.TenantId, sam.UserId));
        Assert.Equal(["People:NoLongerAdministrator", "People:RolesChanged"], (await PeopleActionsAsync(d.TenantId)).Skip(3).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Edit_refuses_bad_bodies_and_changes_nothing()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        var before = await AssignmentsAsync(d.TenantId, sam.UserId);

        foreach (var (body, field) in new (object Body, string Field)[]
                 {
                     (UpdateBody("", false, Assignment(d.Main, d.Roles["Salesperson"])), "displayName"),
                     (UpdateBody(new string('x', 101), false, Assignment(d.Main, d.Roles["Salesperson"])), "displayName"),
                     (UpdateBody("Sam", false), "assignments"),
                     (UpdateBody("Sam", false, Assignment(d.Main, d.Roles["GroupAdmin"])), "assignments"),
                     (UpdateBody("Sam", false, Assignment(Guid.NewGuid(), d.Roles["Salesperson"])), "assignments"),
                 })
            Assert.Contains(field, (await ExpectAsync(HttpStatusCode.BadRequest, UpdateAsync(admin.Client, sam.UserId, body), "validation-failed")).ErrorFields);

        Assert.Equal(before, await AssignmentsAsync(d.TenantId, sam.UserId));
        Assert.Equal("Sam Sales", (await NameOfAsync(d.TenantId, sam.UserId)));
        Assert.Empty(await PeopleActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task Invited_and_deactivated_people_may_be_edited()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var ivy = await InvitedAsync(admin.Client, d);
        var dee = await PersonAsync(d, "Dee Example", ("Technician", [d.Annex]));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, dee.UserId));

        var invited = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, ivy, UpdateBody("Ivy Renamed", true)));
        Assert.Equal(("Invited", true), (invited.Body.GetProperty("state").GetString(), invited.Body.GetProperty("isAdministrator").GetBoolean()));
        Assert.NotEqual(JsonValueKind.Null, invited.Body.GetProperty("invitationExpiresAt").ValueKind);
        var deactivated = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, dee.UserId, UpdateBody("Dee Example", false, Assignment(d.Main, d.Roles["Office"]))));
        Assert.Equal([Store(d.Main, d.Roles["Office"])], Stores(deactivated.Body));
        Assert.Equal("Deactivated", deactivated.Body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task A_role_change_applies_at_once_to_the_signed_in_person()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main, d.Annex]));
        // Cached: not an administrator.
        Assert.Equal(HttpStatusCode.Forbidden, (await sam.Client.GetAsync("/api/admin/people")).StatusCode);

        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId, UpdateBody("Sam Sales", true)));
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/admin/people")).StatusCode);

        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId, UpdateBody("Sam Sales", false, Assignment(d.Main, d.Roles["Salesperson"]))));
        Assert.Equal(HttpStatusCode.Forbidden, (await sam.Client.GetAsync("/api/admin/people")).StatusCode);
    }

    // ---------------------------------------------------------------- guards

    [Fact]
    public async Task You_cannot_deactivate_yourself_or_switch_off_your_own_administrator()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        await AdministratorAsync(d, "Bea Admin");

        await ExpectAsync(HttpStatusCode.Conflict, DeactivateAsync(admin.Client, admin.UserId), "cannot-change-yourself");
        await ExpectAsync(HttpStatusCode.Conflict, UpdateAsync(admin.Client, admin.UserId, UpdateBody("Ada Admin", false, Assignment(d.Main, d.Roles["Salesperson"]))),
            "cannot-change-yourself");
        Assert.Equal(UserStatus.Active, (await UserAsync(d.TenantId, admin.UserId))!.Status);
        Assert.True((await PersonAsync(admin.Client, admin.UserId)).GetProperty("isAdministrator").GetBoolean());

        // Your own name and store roles are yours to change.
        var me = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, admin.UserId, UpdateBody("Ada A. Admin", true, Assignment(d.Main, d.Roles["SalesManager"]))));
        Assert.Equal(("Ada A. Admin", true, true), (me.Body.GetProperty("displayName").GetString(), me.Body.GetProperty("isAdministrator").GetBoolean(),
            me.Body.GetProperty("isYou").GetBoolean()));
        Assert.Equal(["People:NameChanged", "People:RolesChanged"], (await PeopleActionsAsync(d.TenantId)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task An_administrator_demoted_or_deactivated_behind_the_cache_is_refused_on_every_write_and_nothing_changes()
    {
        foreach (var how in new[] { "demoted", "deactivated" })
        {
            var d = await DealershipAsync();
            var stale = await AdministratorAsync(d, "Stan Stale");
            var keeper = await AdministratorAsync(d, "Kay Keeper");
            var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
            var joe = await PersonAsync(d, "Joe Gone", ("Technician", [d.Main]));
            var ivy = await InvitedAsync(keeper.Client, d);
            await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(keeper.Client, joe.UserId));
            // Warm the caller's cached permissions and status, then change them in the database only.
            await ExpectAsync(HttpStatusCode.OK, SendAsync(stale.Client, HttpMethod.Get, "/api/admin/people"));
            if (how == "demoted")
                await DemoteBySqlAsync(d, stale.UserId);
            else
                await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, stale.UserId, UserStatus.Disabled);
            var users = await UserCountAsync(d.TenantId);
            var audit = (await AuditAsync(d.TenantId)).Count;
            var sent = _api.Emails.Sent.Count;

            foreach (var call in new Func<Task<Answer>>[]
                     {
                         () => InviteAsync(stale.Client, InviteBody(NewAddress("new"), "New Person", false, Assignment(d.Main, d.Roles["Salesperson"]))),
                         () => UpdateAsync(stale.Client, sam.UserId, UpdateBody("Sam Renamed", true)),
                         () => SendInvitationAsync(stale.Client, ivy),
                         () => DeactivateAsync(stale.Client, keeper.UserId),
                         () => ReactivateAsync(stale.Client, joe.UserId),
                     })
                await ExpectAsync(HttpStatusCode.Forbidden, call(), "forbidden");

            Assert.Equal(users, await UserCountAsync(d.TenantId));
            Assert.Equal(audit, (await AuditAsync(d.TenantId)).Count);
            Assert.Equal(sent, _api.Emails.Sent.Count);
            Assert.Equal(("Sam Sales", UserStatus.Active), ((await NameOfAsync(d.TenantId, sam.UserId)), (await UserAsync(d.TenantId, keeper.UserId))!.Status));
            Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, joe.UserId))!.Status);
        }
    }

    [Fact]
    public async Task The_last_active_administrator_invariant_counts_active_administrators_only()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        // An Invited administrator does not count.
        var (ivy, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, NewAddress("ivy"), "Ivy Invited");
        await AssignAsync(d.TenantId, ivy, d.Roles["GroupAdmin"], d.Main, d.Annex);
        // Group Admin at one store of two is not an administrator.
        var pat = await PersonAsync(d, "Pat Partial", ("GroupAdmin", [d.Main]));

        await using var db = TenantScope.Create(Sql, d.TenantId, ada.UserId);
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            Assert.True(await AdminEndpoints.AnActiveAdministratorRemainsAsync(db, d.TenantId, default));
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE platform.UserRooftopRole WHERE TenantId = {d.TenantId} AND UserId = {ada.UserId} AND RoleId = {d.Roles["GroupAdmin"]} AND RooftopId = {d.Annex}");
            Assert.False(await AdminEndpoints.AnActiveAdministratorRemainsAsync(db, d.TenantId, default));
            await tx.RollbackAsync();
        }
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE platform.[User] SET Status = N'Disabled' WHERE TenantId = {d.TenantId} AND Id = {ada.UserId}");
            Assert.False(await AdminEndpoints.AnActiveAdministratorRemainsAsync(db, d.TenantId, default));
            await tx.RollbackAsync();
        }
        // A second Active administrator keeps the dealership administered.
        var bea = await AdministratorAsync(d, "Bea Admin");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE platform.[User] SET Status = N'Disabled' WHERE TenantId = {d.TenantId} AND Id = {ada.UserId}");
            Assert.True(await AdminEndpoints.AnActiveAdministratorRemainsAsync(db, d.TenantId, default));
            await tx.RollbackAsync();
        }
        Assert.NotEqual(Guid.Empty, pat.UserId);
        Assert.NotEqual(Guid.Empty, bea.UserId);
    }

    [Fact]
    public async Task Two_administrators_changing_each_other_at_once_never_leave_the_dealership_without_one()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d, "Ada Admin");
        var bea = await AdministratorAsync(d, "Bea Admin");
        var permissions = _api.Services.GetRequiredService<PermissionCache>();
        var statuses = _api.Services.GetRequiredService<UserStatusCache>();
        var adminsOnly = UpdateBody("Kept Name", false, Assignment(d.Main, d.Roles["Salesperson"]));

        for (var i = 0; i < 12; i++)
        {
            // Demote each other, deactivate each other, or one of each.
            Func<SignedInUser, SignedInUser, Task<Answer>> first = (i % 3) switch
            {
                0 => (me, them) => UpdateAsync(me.Client, them.UserId, adminsOnly),
                1 => (me, them) => DeactivateAsync(me.Client, them.UserId),
                _ => (me, them) => UpdateAsync(me.Client, them.UserId, adminsOnly),
            };
            Func<SignedInUser, SignedInUser, Task<Answer>> second = (i % 3) switch
            {
                0 => (me, them) => UpdateAsync(me.Client, them.UserId, adminsOnly),
                1 => (me, them) => DeactivateAsync(me.Client, them.UserId),
                _ => (me, them) => DeactivateAsync(me.Client, them.UserId),
            };
            var answers = await Task.WhenAll(first(ada, bea), second(bea, ada));

            Assert.True(answers.Count(a => a.Status is HttpStatusCode.OK or HttpStatusCode.NoContent) == 1,
                $"iteration {i}: {string.Join(" / ", answers.Select(a => $"{(int)a.Status} {a.Body}"))}");
            Assert.All(answers.Where(a => a.Status is not (HttpStatusCode.OK or HttpStatusCode.NoContent)),
                a => Assert.Contains(a.Type, new[] { Forbidden, Errors + "tenant-access-denied", Errors + "last-administrator" }));
            await using (var db = TenantScope.Create(Sql, d.TenantId))
                Assert.True(await AdminEndpoints.AnActiveAdministratorRemainsAsync(db, d.TenantId, default), $"iteration {i}");

            // Both administrators again, with fresh caches, for the next round.
            await using (var db = TenantScope.Create(Sql, d.TenantId))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE platform.[User] SET Status = N'Active' WHERE TenantId = {d.TenantId}");
                await db.Database.ExecuteSqlInterpolatedAsync($"DELETE platform.UserRooftopRole WHERE TenantId = {d.TenantId}");
            }
            await AssignAsync(d.TenantId, ada.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
            await AssignAsync(d.TenantId, bea.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
            foreach (var user in new[] { ada, bea })
            {
                await permissions.InvalidateAsync(d.TenantId, user.UserId);
                await statuses.InvalidateAsync(d.TenantId, user.UserId);
            }
        }
    }

    [Fact]
    public async Task The_dealership_lock_gives_up_after_its_timeout_and_answers_503()
    {
        var d = await DealershipAsync();
        await using var holder = new SqlConnection(Sql.AppConnectionString);
        await holder.OpenAsync();
        await using var held = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var command = holder.CreateCommand())
        {
            command.Transaction = held;
            command.CommandText = "EXEC sys.sp_getapplock @Resource = @r, @LockMode = N'Exclusive', @LockOwner = N'Transaction'";
            command.Parameters.AddWithValue("@r", AdminEndpoints.PeopleLockResource(d.TenantId));
            await command.ExecuteNonQueryAsync();
        }

        await using var db = TenantScope.Create(Sql, d.TenantId);
        await using var tx = await db.Database.BeginTransactionAsync();
        var error = await Assert.ThrowsAsync<SqlException>(() => AdminEndpoints.LockPeopleAsync(db, d.TenantId, 200, default));
        Assert.Equal(AdminEndpoints.PeopleLockBusyError, error.Number);
        var problem = Assert.IsType<ProblemHttpResult>(AdminEndpoints.PeopleBusy());
        Assert.Equal((503, Errors + "service-unavailable"), (problem.StatusCode, problem.ProblemDetails.Type));

        // Another dealership's lock is its own.
        var other = await DealershipAsync();
        await using var otherDb = TenantScope.Create(Sql, other.TenantId);
        await using var otherTx = await otherDb.Database.BeginTransactionAsync();
        await AdminEndpoints.LockPeopleAsync(otherDb, other.TenantId, 200, default);
    }

    // ---------------------------------------------------------------- hourly limit

    [Fact]
    public async Task At_most_twenty_invitation_emails_an_hour_per_dealership()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var bea = await AdministratorAsync(d, "Bea Admin");
        var first = await InvitedAsync(admin.Client, d);
        for (var i = 1; i < 19; i++)
            await InvitedAsync(i % 2 == 0 ? admin.Client : bea.Client, d);
        // Send again counts too: the twentieth.
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(bea.Client, first));
        var people = await UserCountAsync(d.TenantId);
        var sent = _api.Emails.Sent.Count;

        var refused = await ExpectAsync(HttpStatusCode.TooManyRequests,
            InviteAsync(admin.Client, InviteBody(NewAddress("late"), "Late Example", false, Assignment(d.Main, d.Roles["Salesperson"]))), "rate-limited");
        Assert.True(int.Parse(refused.Response.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 3600);
        await ExpectAsync(HttpStatusCode.TooManyRequests, SendInvitationAsync(bea.Client, first), "rate-limited");
        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Equal(sent, _api.Emails.Sent.Count);

        // A validation failure or an address in use is answered before the limit is counted; another dealership has its own.
        await ExpectAsync(HttpStatusCode.BadRequest, InviteAsync(admin.Client, InviteBody("", "Nobody", true)), "validation-failed");
        var other = await DealershipAsync();
        await InvitedAsync((await AdministratorAsync(other)).Client, other);
    }

    [Fact]
    public async Task With_redis_down_the_hourly_limit_fails_open()
    {
        var down = await ConnectionMultiplexer.ConnectAsync(
            new RedisOptions { ConnectionString = "127.0.0.1:1,connectTimeout=300,syncTimeout=300,asyncTimeout=300" }.ToConfiguration());
        await using var api = new ApiFactory(_platform)
        {
            ConfigureServices = services => services.AddSingleton<IRateLimiter>(sp =>
                new RedisRateLimiter(down, sp.GetRequiredService<RedisKeys>(), NullLogger<RedisRateLimiter>.Instance)),
        };
        var d = await DealershipAsync();
        var admin = await TestSignIn.CreateAsync(Sql, api.NewClient, d.TenantId, api.Time, displayName: "Ada Admin");
        await AssignAsync(d.TenantId, admin.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);

        for (var i = 0; i < 21; i++)
            await ExpectAsync(HttpStatusCode.Created,
                InviteAsync(admin.Client, InviteBody(NewAddress("open"), $"Open Example {i}", false, Assignment(d.Main, d.Roles["Salesperson"]))));
        down.Dispose();
    }

    // ---------------------------------------------------------------- follow-up: limit counted under the lock (F1)

    /// <summary>Holds the dealership's People lock on a connection of its own until disposed (rolled back, lock released).</summary>
    private sealed class PeopleLockHolder(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    private async Task<PeopleLockHolder> HoldPeopleLockAsync(Guid tenantId)
    {
        var connection = new SqlConnection(Sql.AppConnectionString);
        await connection.OpenAsync();
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "EXEC sys.sp_getapplock @Resource = @r, @LockMode = N'Exclusive', @LockOwner = N'Transaction';";
        command.Parameters.AddWithValue("@r", AdminEndpoints.PeopleLockResource(tenantId));
        await command.ExecuteNonQueryAsync();
        return new PeopleLockHolder(connection, transaction);
    }

    /// <summary>Waits (polling the lock manager, at most 30 s) until <paramref name="count"/> requests wait for an application lock.</summary>
    private async Task WaitForApplockWaitersAsync(int count)
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString);
        for (var i = 0; i < 600; i++)
        {
            var waiting = (int)(await Db.ScalarAsync(admin,
                "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()"))!;
            if (waiting >= count)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Fewer than {count} requests waited for the People lock.");
    }

    [Fact]
    public async Task Refused_attempts_and_a_lost_address_race_do_not_count_against_the_hourly_limit()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var bea = await AdministratorAsync(d, "Bea Admin");
        var stale = await AdministratorAsync(d, "Stan Stale");
        await ExpectAsync(HttpStatusCode.OK, SendAsync(stale.Client, HttpMethod.Get, "/api/admin/people"));
        await DemoteBySqlAsync(d, stale.UserId);

        // The reviewer's probe: 20 invitations by an administrator demoted behind the cache are refused and count nothing.
        for (var i = 0; i < 20; i++)
            await ExpectAsync(HttpStatusCode.Forbidden,
                InviteAsync(stale.Client, InviteBody(NewAddress("stale"), $"Stale Pick {i}", false, Assignment(d.Main, d.Roles["Salesperson"]))), "forbidden");

        // The real administrator's next invitation goes out (the first counted).
        await InvitedAsync(admin.Client, d, name: "First Real");

        // Two administrators invite the same address at once; both pass the quick check and meet under the lock. One counts.
        var address = NewAddress("race");
        Answer[] race;
        await using (var holder = await HoldPeopleLockAsync(d.TenantId))
        {
            var first = InviteAsync(admin.Client, InviteBody(address, "Rae First", false, Assignment(d.Main, d.Roles["Salesperson"])));
            var second = InviteAsync(bea.Client, InviteBody(address, "Rae Second", false, Assignment(d.Main, d.Roles["Salesperson"])));
            await WaitForApplockWaitersAsync(2);
            await holder.DisposeAsync();
            race = await Task.WhenAll(first, second);
        }
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], race.Select(a => a.Status).Order());
        Assert.Equal(Errors + "person-address-in-use", race.Single(a => a.Status == HttpStatusCode.Conflict).Type);

        // So 18 more go out (20 in all), and the 21st real attempt is refused with nothing created.
        for (var i = 0; i < 18; i++)
            await InvitedAsync(i % 2 == 0 ? admin.Client : bea.Client, d, name: $"Real Pick {i}");
        var people = await UserCountAsync(d.TenantId);
        await ExpectAsync(HttpStatusCode.TooManyRequests,
            InviteAsync(admin.Client, InviteBody(NewAddress("late"), "Late Example", false, Assignment(d.Main, d.Roles["Salesperson"]))), "rate-limited");
        Assert.Equal(people, await UserCountAsync(d.TenantId));
    }

    // ---------------------------------------------------------------- follow-up: a racing acceptance (F2, F3)

    [Fact]
    public async Task Send_again_racing_an_acceptance_is_retried_after_the_deadlock_and_answers_not_invitable()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("ace");
        var ace = await InvitedAsync(admin.Client, d, address, "Ace Example");
        var emails = _api.Emails.Sent.Count(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));
        var inviteId = (Guid)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT Id FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", ace)))!;

        // A second connection takes the acceptance's locks in its order (usp_AcceptInviteLink): the invitation row first, then the person.
        // Its deadlock priority makes the People write the victim, deterministically.
        await using var accept = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId);
        var spid = Convert.ToInt32(await Db.ScalarAsync(accept, "SELECT @@SPID"), System.Globalization.CultureInfo.InvariantCulture);
        await using var tx = (SqlTransaction)await accept.BeginTransactionAsync();
        async Task ExecAsync(string sql, params (string Name, object Value)[] args)
        {
            await using var command = accept.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            foreach (var (name, value) in args)
                command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
        await ExecAsync("SET DEADLOCK_PRIORITY HIGH");
        await ExecAsync("UPDATE [identity].Invite SET UsedAt = SYSUTCDATETIME() WHERE Id = @i", ("@i", inviteId));

        // Send again: it locks the person, then usp_CreateInvite waits for the invitation row the acceptance holds.
        var sendAgain = SendInvitationAsync(admin.Client, ace);
        await using (var watcher = await Db.OpenAsync(Sql.AdminConnectionString))
        {
            for (var i = 0; ; i++)
            {
                if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                    break;
                Assert.True(i < 600, "The People write never waited for the acceptance.");
                await Task.Delay(50);
            }
        }
        // The acceptance now updates the person: a deadlock, which the People write loses; it runs again after this commits.
        await ExecAsync("UPDATE platform.[User] SET IdentityProviderSubject = @s, Status = N'Active' WHERE TenantId = @t AND Id = @u",
            ("@s", Guid.NewGuid().ToString("D")), ("@t", d.TenantId), ("@u", ace));
        await tx.CommitAsync();

        await ExpectAsync(HttpStatusCode.Conflict, sendAgain, "person-not-invitable");
        var person = await UserAsync(d.TenantId, ace);
        Assert.Equal((UserStatus.Active, true), (person!.Status, person.IdentityProviderSubject is not null));
        Assert.Equal(0, (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", ace)))!);
        Assert.Equal(["People:Invited"], await PeopleActionsAsync(d.TenantId));
        Assert.Equal(emails, _api.Emails.Sent.Count(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Runs <see cref="BeforeCommit"/> (once, then cleared) just before a transaction of the API's context commits.</summary>
    private sealed class BeforeCommitHook : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        public Func<DbContext, Task<bool>>? BeforeCommit { get; set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult> TransactionCommittingAsync(
            System.Data.Common.DbTransaction transaction, Microsoft.EntityFrameworkCore.Diagnostics.TransactionEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (BeforeCommit is { } hook && eventData.Context is { } context && await hook(context))
                BeforeCommit = null;
            return result;
        }
    }

    [Fact]
    public async Task A_role_removed_by_an_edit_is_refused_at_once_even_if_the_cache_was_filled_again_before_the_commit()
    {
        var hook = new BeforeCommitHook();
        await using var api = new ApiFactory(_platform)
        {
            ConfigureServices = s => s.ConfigureDbContext<DealerPlatform.Data.PlatformDbContext>(o => o.AddInterceptors(hook)),
        };
        var d = await DealershipAsync();
        var admin = await TestSignIn.CreateAsync(Sql, api.NewClient, d.TenantId, api.Time, displayName: "Ada Admin");
        await AssignAsync(d.TenantId, admin.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
        var sam = await TestSignIn.CreateAsync(Sql, api.NewClient, d.TenantId, api.Time, displayName: "Sam Admin");
        await AssignAsync(d.TenantId, sam.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
        // Sam's permissions, as administrator, are cached.
        await ExpectAsync(HttpStatusCode.OK, SendAsync(sam.Client, HttpMethod.Get, "/api/admin/people"));
        var redis = api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        var key = api.Services.GetRequiredService<RedisKeys>().Tenant(d.TenantId, $"perm:{sam.UserId:N}");
        var cached = await redis.StringGetAsync(key);
        Assert.True(cached.HasValue);

        // A slow request of Sam's read the old roles before the change and writes them to the cache after the save's own eviction and
        // before the commit: the moment the post-commit eviction exists for.
        hook.BeforeCommit = async context =>
        {
            if (!context.ChangeTracker.Entries<User>().Any(e => e.Entity.Id == sam.UserId))
                return false;
            await redis.StringSetAsync(key, cached, PermissionCache.CacheLifetime);
            return true;
        };
        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, sam.UserId, UpdateBody("Sam Admin", false, Assignment(d.Main, d.Roles["Salesperson"]))));
        Assert.Null(hook.BeforeCommit);

        await ExpectAsync(HttpStatusCode.Forbidden, SendAsync(sam.Client, HttpMethod.Get, "/api/admin/people"));
    }

    // ---------------------------------------------------------------- follow-up: one plain address per mailbox (F4)

    [Fact]
    public async Task Only_one_plain_address_per_mailbox_and_a_name_without_hidden_characters_are_accepted()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sales = Assignment(d.Main, d.Roles["Salesperson"]);
        string Unique(string local) => $"{local}{Guid.NewGuid():N}";
        var people = await UserCountAsync(d.TenantId);

        foreach (var bad in new[]
                 {
                     $"{Unique("ivy")}@example.com.",              // trailing dot in the domain
                     $"{Unique("ivy")}\u200B@example.com",         // zero-width space (format)
                     $"{Unique("ivy")}@exa\u00ADmple.com",         // soft hyphen (format)
                     $"\uFEFF{Unique("ivy")}@example.com",         // byte order mark (format)
                     $"{Unique("ivy")}\u0001@example.com",         // control
                     $"{Unique("ivy")}\u2028x@example.com",        // line separator inside
                     $"\"{Unique("ivy")}\"@example.com",           // quoted local part
                     $"\"{Unique("i v")}\"@example.com",
                     $"{Unique("ivy")}@[192.0.2.1]",               // IP literal
                     $"{Unique("ivy")}@[IPv6:2001:db8::1]",
                     $"{Unique("ivy")}@192.0.2.1",                 // a bare IP address
                     $"{Unique("a")}@b@example.com",               // two @
                 })
        {
            var answer = await ExpectAsync(HttpStatusCode.BadRequest, InviteAsync(admin.Client, InviteBody(bad, "Ivy Example", false, sales)), "validation-failed");
            Assert.True(answer.ErrorFields.SequenceEqual(["email"]), $"{bad}: {answer.Body}");
        }
        foreach (var bad in new[] { "Ivy\u200BExample", "Ivy\u00ADExample", "Ivy\u0007", "Ivy\nExample", "Ivy\u2029Example" })
        {
            var answer = await ExpectAsync(HttpStatusCode.BadRequest,
                InviteAsync(admin.Client, InviteBody(NewAddress("ivy"), bad, false, sales)), "validation-failed");
            Assert.True(answer.ErrorFields.SequenceEqual(["displayName"]), $"{JsonSerializer.Serialize(bad)}: {answer.Body}");
            var sam = await InvitedAsync(admin.Client, d, name: "Sam Example");
            Assert.Contains("displayName", (await ExpectAsync(HttpStatusCode.BadRequest, UpdateAsync(admin.Client, sam, UpdateBody(bad, false, sales)),
                "validation-failed")).ErrorFields);
        }
        Assert.Equal(people + 5, await UserCountAsync(d.TenantId));

        // Still accepted: case and surrounding spaces kept apart from the address, tags and subdomains, punctuation and accents in a name.
        var mixed = $"First.Last+Tag{Guid.NewGuid():N}@Sub.Example.com";
        var person = (await ExpectAsync(HttpStatusCode.Created,
            InviteAsync(admin.Client, InviteBody("  " + mixed + "\t", " Zoë O'Brien-Smith ", false, sales)))).Body.GetProperty("person");
        Assert.Equal((mixed, "Zoë O'Brien-Smith"), (person.GetProperty("email").GetString(), person.GetProperty("displayName").GetString()));
        await ExpectAsync(HttpStatusCode.Conflict, InviteAsync(admin.Client, InviteBody(mixed.ToLowerInvariant(), "Someone", false, sales)), "person-address-in-use");
    }

    [Fact]
    public async Task A_name_may_hold_the_zero_width_joiners_that_Persian_and_Indic_names_need_but_no_other_hidden_character()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sales = Assignment(d.Main, d.Roles["Salesperson"]);
        // "Mohammad-Ali" in Persian, with a zero width non-joiner (U+200C); and a Devanagari name with a zero width joiner (U+200D).
        const string persian = "\u0645\u062D\u0645\u062F\u200C\u0639\u0644\u06CC";
        const string joined = "\u0915\u094D\u200D\u0937";

        var invited = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(NewAddress("nima"), persian, false, sales))))
            .Body.GetProperty("person");
        Assert.Equal(persian, invited.GetProperty("displayName").GetString());
        var id = invited.GetProperty("id").GetGuid();
        var edited = await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, id, UpdateBody(joined + " " + persian, false, sales)));
        Assert.Equal(joined + " " + persian, edited.Body.GetProperty("displayName").GetString());

        // Every other format character is still refused: zero width space, a bidi override, a bidi mark and an isolate among them.
        foreach (var bad in new[] { "Ivy\u200BExample", "Ivy\u202EExample", "Ivy\u200FExample", "Ivy\u2066Example", "Ivy\u00ADExample", "Ivy\uFEFFExample" })
        {
            Assert.Contains("displayName", (await ExpectAsync(HttpStatusCode.BadRequest,
                InviteAsync(admin.Client, InviteBody(NewAddress("ivy"), bad, false, sales)), "validation-failed")).ErrorFields);
            Assert.Contains("displayName", (await ExpectAsync(HttpStatusCode.BadRequest, UpdateAsync(admin.Client, id, UpdateBody(bad, false, sales)),
                "validation-failed")).ErrorFields);
        }
        // The address rule is unchanged: no joiner in an address.
        Assert.Contains("email", (await ExpectAsync(HttpStatusCode.BadRequest,
            InviteAsync(admin.Client, InviteBody($"a\u200C{Guid.NewGuid():N}@example.com", "Ivy Example", false, sales)), "validation-failed")).ErrorFields);
    }

    // ---------------------------------------------------------------- view as

    [Fact]
    public async Task Staff_viewing_as_the_dealer_cannot_write_with_or_without_a_session()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        var ivy = await InvitedAsync(admin.Client, d);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var session = (await ImpersonationTestSessions.StartSessionAsync(op, d.TenantId)).SessionId.ToString("D");
        var users = await UserCountAsync(d.TenantId);
        var sent = _api.Emails.Sent.Count;

        foreach (var withSession in new[] { session, null })
        {
            foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
                     {
                         (HttpMethod.Post, "/api/admin/people", InviteBody(NewAddress("staff"), "Staff Pick", true)),
                         (HttpMethod.Put, $"/api/admin/people/{sam.UserId}", UpdateBody("Sam Renamed", true)),
                         (HttpMethod.Post, $"/api/admin/people/{ivy}/invitation", null),
                         (HttpMethod.Post, $"/api/admin/people/{sam.UserId}/deactivate", null),
                         (HttpMethod.Post, $"/api/admin/people/{sam.UserId}/reactivate", null),
                     })
                await ExpectAsync(HttpStatusCode.Forbidden, SendAsync(op.Client, method, path, body, d.TenantId, withSession), "forbidden");
        }

        Assert.Equal(users, await UserCountAsync(d.TenantId));
        Assert.Equal(sent, _api.Emails.Sent.Count);
        Assert.Equal(("Sam Sales", UserStatus.Active), ((await NameOfAsync(d.TenantId, sam.UserId)), (await UserAsync(d.TenantId, sam.UserId))!.Status));
        Assert.Equal(["People:Invited"], await PeopleActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task Each_write_handler_refuses_an_impersonating_request_before_reading_anything()
    {
        var request = new RequestTenantContext();
        request.SetImpersonation(Guid.NewGuid(), "operator-subject", Guid.NewGuid(), "Checking the dealer's people");
        var context = new DefaultHttpContext();
        var id = Guid.NewGuid();

        // Null services: a handler that touched any of them would throw instead of answering.
        foreach (var call in new Func<Task<IResult>>[]
                 {
                     () => AdminEndpoints.InvitePersonAsync(new AdminEndpoints.InvitePersonRequest("a@example.com", "A", true, null), context, request, null!, null!, null!, null!, null!, null!, default),
                     () => AdminEndpoints.UpdatePersonAsync(id, new AdminEndpoints.UpdatePersonRequest("A", true, null), request, null!, null!, null!, null!, null!, default),
                     () => AdminEndpoints.SendInvitationAsync(id, context, request, null!, null!, null!, null!, default),
                     () => AdminEndpoints.DeactivatePersonAsync(id, request, null!, null!, default),
                     () => AdminEndpoints.ReactivatePersonAsync(id, request, null!, null!, default),
                 })
        {
            var problem = Assert.IsType<ProblemHttpResult>(await call());
            Assert.Equal((403, Forbidden), (problem.StatusCode, problem.ProblemDetails.Type));
        }
    }

    // ---------------------------------------------------------------- audit and History

    [Fact]
    public async Task Every_change_is_one_history_entry_with_roles_before_and_after_and_no_token_or_address()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("hal");
        var hal = (await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(address, "Hal Example", false,
            Assignment(d.Main, d.Roles["Salesperson"]))))).Body.GetProperty("person").GetProperty("id").GetGuid();
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, hal));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, hal));
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, hal));
        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, hal, UpdateBody("Hal Renamed", true,
            Assignment(d.Main, d.Roles["SalesManager"]), Assignment(d.Annex, d.Roles["Technician"], d.Roles["Salesperson"]))));
        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(admin.Client, hal, UpdateBody("Hal Renamed", false, Assignment(d.Main, d.Roles["SalesManager"]))));
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, sam.UserId));
        await ExpectAsync(HttpStatusCode.NoContent, ReactivateAsync(admin.Client, sam.UserId));
        // The staff console's re-send shows as sent again, by DealerDynamo staff.
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/users/{hal}/invite"));

        var history = (await ExpectAsync(HttpStatusCode.OK, SendAsync(admin.Client, HttpMethod.Get, "/api/admin/history?take=200"))).Body
            .EnumerateArray().Where(r => r.GetProperty("what").GetString() == "Person").Reverse().ToList();
        Assert.All(history, r => Assert.Equal(["action", "actor", "at", "entityType", "person", "rooftopId", "settingKey", "what"],
            r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        // Oldest first. The rows one request writes may share a timestamp (milliseconds), so within each edit they are put in a fixed order.
        static string Key(JsonElement r) => $"{r.GetProperty("action").GetString()} {r.GetProperty("actor").GetString()}";
        history = [.. history.Take(4), .. history.Skip(4).Take(3).OrderBy(Key, StringComparer.Ordinal), .. history.Skip(7).Take(2).OrderBy(Key, StringComparer.Ordinal),
            .. history.Skip(9)];
        Assert.Equal(
        [
            "People:Invited Ada Admin", "People:InvitationSent Ada Admin", "People:InvitationWithdrawn Ada Admin", "People:InvitedAgain Ada Admin",
            "People:MadeAdministrator Ada Admin", "People:NameChanged Ada Admin", "People:RolesChanged Ada Admin",
            "People:NoLongerAdministrator Ada Admin", "People:RolesChanged Ada Admin",
            "People:Deactivated Ada Admin", "People:Reactivated Ada Admin", "Ops:ResendInvite DealerDynamo staff",
        ], history.Select(Key));
        Assert.All(history, r =>
        {
            Assert.Equal("User", r.GetProperty("entityType").GetString());
            Assert.Equal(JsonValueKind.Null, r.GetProperty("settingKey").ValueKind);
            Assert.Equal(JsonValueKind.Null, r.GetProperty("rooftopId").ValueKind);
            Assert.Equal(["administrator", "after", "before", "personId", "personName"],
                r.GetProperty("person").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        });
        Assert.All(history.Where((_, i) => i is not (9 or 10)), r =>
            Assert.Equal((hal, "Hal Renamed"), (r.GetProperty("person").GetProperty("personId").GetGuid(), r.GetProperty("person").GetProperty("personName").GetString())));
        Assert.Equal((sam.UserId, "Sam Sales"), (history[9].GetProperty("person").GetProperty("personId").GetGuid(), history[9].GetProperty("person").GetProperty("personName").GetString()));

        static string[] Roles(JsonElement r, string side) => r.GetProperty("person").GetProperty(side).ValueKind == JsonValueKind.Null ? ["none"]
            : [.. r.GetProperty("person").GetProperty(side).EnumerateArray()
                .Select(s => $"{s.GetProperty("rooftopId").GetGuid()}: {string.Join(", ", s.GetProperty("roles").EnumerateArray().Select(x => x.GetString()))}")];
        // Invited: what they were given; roles changed: before and after, stores by name, roles in template order.
        Assert.Equal(["none"], Roles(history[0], "before"));
        Assert.Equal([$"{d.Main}: Salesperson"], Roles(history[0], "after"));
        Assert.Equal([$"{d.Main}: Salesperson"], Roles(history[6], "before"));
        Assert.Equal([$"{d.Annex}: Salesperson, Technician", $"{d.Main}: Sales Manager"], Roles(history[6], "after"));
        Assert.Equal([$"{d.Annex}: Salesperson, Technician", $"{d.Main}: Sales Manager"], Roles(history[8], "before"));
        Assert.Equal([$"{d.Main}: Sales Manager"], Roles(history[8], "after"));
        // Whether the person was invited as an administrator: on the invitation only.
        Assert.False(history[0].GetProperty("person").GetProperty("administrator").GetBoolean());
        Assert.All(history.Skip(1), r => Assert.Equal(JsonValueKind.Null, r.GetProperty("person").GetProperty("administrator").ValueKind));
        foreach (var i in new[] { 1, 2, 3, 4, 5, 7, 9, 10, 11 })
            Assert.Equal(["none", "none"], [.. Roles(history[i], "before"), .. Roles(history[i], "after")]);

        // The People rows hold ids and role names: never the address, a name or a token.
        var tokens = _api.Emails.Sent.Where(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase)).Select(e => TokenOf(e.Link)).ToList();
        Assert.Equal(4, tokens.Count);
        var rows = await AuditAsync(d.TenantId);
        Assert.All(rows.Where(r => r.Action.StartsWith("People:", StringComparison.Ordinal)), r =>
        {
            Assert.Equal(("User", admin.UserId), (r.EntityType, r.UserId));
            var json = r.AfterJson ?? "";
            Assert.DoesNotContain(address, json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Hal", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Sam", json, StringComparison.Ordinal);
        });
        Assert.All(rows, r => Assert.All(tokens, t => Assert.DoesNotContain(t, (r.BeforeJson ?? "") + (r.AfterJson ?? ""), StringComparison.Ordinal)));
    }

    // ---------------------------------------------------------------- final review: the staff console's re-send and the reviewers' probes

    private Task<Answer> StaffResendAsync(HttpClient op, Guid tenantId, Guid userId) =>
        SendAsync(op, HttpMethod.Post, $"/ops/tenants/{tenantId}/users/{userId}/invite");

    private async Task<int> UnusedInvitationsAsync(Guid userId) => (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
        "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", userId)))!;

    private int EmailsTo(string address) => _api.Emails.Sent.Count(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));

    private async Task<Answer> AcceptAsync(string token)
    {
        var invitee = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(invitee);
        return await SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token, password = TestSignIn.Password });
    }

    [Fact]
    public async Task A_staff_resend_waits_for_the_dealerships_People_lock()
    {
        // A2: the staff console's re-send takes the lock every People write of the dealership takes, so staff and dealer sends run one at a time.
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("lok");
        var id = await InvitedAsync(admin.Client, d, address, "Lok Example");
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var sent = EmailsTo(address);

        Task<Answer> resend;
        await using (var holder = await HoldPeopleLockAsync(d.TenantId))
        {
            resend = StaffResendAsync(op.Client, d.TenantId, id);
            await WaitForApplockWaitersAsync(1);
            Assert.False(resend.IsCompleted);
            Assert.Equal(sent, EmailsTo(address));
        }
        await ExpectAsync(HttpStatusCode.NoContent, resend);
        Assert.Equal(sent + 1, EmailsTo(address));
        Assert.Equal(1, await UnusedInvitationsAsync(id));
    }

    [Fact]
    public async Task A_staff_resend_to_a_withdrawn_invitation_is_refused_and_does_not_bring_the_person_back()
    {
        // A5 (a)
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("wil");
        var id = await InvitedAsync(admin.Client, d, address, "Wil Example");
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));
        var withdrawn = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var sent = EmailsTo(address);
        var unused = await UnusedInvitationsAsync(id);

        await ExpectAsync(HttpStatusCode.Conflict, StaffResendAsync(op.Client, d.TenantId, id));

        Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, id))!.Status);
        Assert.Equal(unused, await UnusedInvitationsAsync(id)); // no new invitation
        await ExpectAsync(HttpStatusCode.BadRequest, AcceptAsync(withdrawn), "invalid-invite");
        Assert.Equal(sent, EmailsTo(address));
        Assert.Equal(["People:Invited", "People:InvitationWithdrawn"], await PeopleActionsAsync(d.TenantId));
        Assert.DoesNotContain(await AuditAsync(d.TenantId), r => r.Action == AdminEndpoints.PeopleActions.StaffResend);
        var person = await PersonAsync(admin.Client, id);
        Assert.Equal(("Deactivated", true), (person.GetProperty("state").GetString(), person.GetProperty("invitationWithdrawn").GetBoolean()));
    }

    [Fact]
    public async Task Send_again_by_the_dealer_then_by_staff_leaves_one_unused_invitation_and_only_the_latest_link_works()
    {
        // A5 (b)
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var address = NewAddress("seq");
        var id = await InvitedAsync(admin.Client, d, address, "Seq Example");
        var first = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        await ExpectAsync(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        var second = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        await ExpectAsync(HttpStatusCode.NoContent, StaffResendAsync(op.Client, d.TenantId, id));
        var third = TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address));
        Assert.Equal(3, new[] { first, second, third }.Distinct(StringComparer.Ordinal).Count());

        Assert.Equal(1, await UnusedInvitationsAsync(id));
        await ExpectAsync(HttpStatusCode.BadRequest, AcceptAsync(first), "invalid-invite");
        await ExpectAsync(HttpStatusCode.BadRequest, AcceptAsync(second), "invalid-invite");
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(third));
        Assert.Equal(UserStatus.Active, (await UserAsync(d.TenantId, id))!.Status);
        Assert.Equal(0, await UnusedInvitationsAsync(id));
    }

    [Fact]
    public async Task A_deactivated_person_who_resets_their_password_and_signs_in_is_still_refused_everywhere()
    {
        // A5 (c)
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, sam.UserId));

        var anonymous = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(anonymous);
        await ExpectAsync(HttpStatusCode.Accepted, SendAsync(anonymous, HttpMethod.Post, "/api/account/password/forgot", new { email = sam.Email }));
        var link = new Uri((await _api.Emails.WaitForAsync(AccountEmailKind.PasswordReset, sam.Email)).Link!);
        const string newPassword = "Brand-New-Password-7";
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(anonymous, HttpMethod.Post, "/api/account/password/reset",
            new { email = sam.Email, token = QueryHelpers.ParseQuery(link.Query)["token"].ToString(), newPassword }));

        // The authenticator code of a later time step (the sign-in that made Sam spent the earlier ones).
        _api.Time.Advance(TimeSpan.FromMinutes(2));
        var fresh = _api.NewClient();
        await TestSignIn.SignInWithTotpAsync(fresh, sam.Email, newPassword, sam.AuthenticatorKey, _api.Time.GetUtcNow());
        foreach (var path in new[] { "/api/me", "/api/chat/summary", "/api/admin/people" })
            await ExpectAsync(HttpStatusCode.Forbidden, SendAsync(fresh, HttpMethod.Get, path));
        Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, sam.UserId))!.Status);
    }

    [Fact]
    public async Task Another_dealerships_people_are_not_found_by_any_write_and_never_appear_in_History()
    {
        // A5 (d)
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        await InvitedAsync(admin.Client, d, name: "Own Example");
        var other = await DealershipAsync();
        var otherAdmin = await AdministratorAsync(other, "Oda Elsewhere");
        var invited = await InvitedAsync(otherAdmin.Client, other, name: "Ina Elsewhere");
        var joined = await PersonAsync(other, "Jon Elsewhere", ("Salesperson", [other.Main]));
        var deactivated = await PersonAsync(other, "Dee Elsewhere", ("Salesperson", [other.Main]));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(otherAdmin.Client, deactivated.UserId));
        await ExpectAsync(HttpStatusCode.OK, UpdateAsync(otherAdmin.Client, joined.UserId, UpdateBody("Jon Renamed", false, Assignment(other.Main, other.Roles["BdcAgent"]))));
        var strangers = new[] { invited, joined.UserId, deactivated.UserId, otherAdmin.UserId };

        foreach (var id in strangers)
        {
            await ExpectAsync(HttpStatusCode.NotFound, UpdateAsync(admin.Client, id, UpdateBody("Abe", true)), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, SendInvitationAsync(admin.Client, id), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, DeactivateAsync(admin.Client, id), "not-found");
            await ExpectAsync(HttpStatusCode.NotFound, ReactivateAsync(admin.Client, id), "not-found");
        }

        var history = await ExpectAsync(HttpStatusCode.OK, SendAsync(admin.Client, HttpMethod.Get, "/api/admin/history?take=200"));
        var people = history.Body.EnumerateArray().Where(r => r.GetProperty("person").ValueKind == JsonValueKind.Object)
            .Select(r => r.GetProperty("person").GetProperty("personId").GetGuid()).ToList();
        Assert.NotEmpty(people);
        Assert.All(strangers, id => Assert.DoesNotContain(id.ToString(), history.Body.GetRawText(), StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("Elsewhere", history.Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("Jon Renamed", history.Body.GetRawText(), StringComparison.Ordinal);
        // Nothing of the other dealership changed.
        Assert.Equal(UserStatus.Invited, (await UserAsync(other.TenantId, invited))!.Status);
        Assert.Equal(UserStatus.Active, (await UserAsync(other.TenantId, joined.UserId))!.Status);
        Assert.Equal(UserStatus.Disabled, (await UserAsync(other.TenantId, deactivated.UserId))!.Status);
    }

    [Fact]
    public async Task No_problem_History_entry_or_log_line_holds_the_address_or_a_token_and_the_name_only_where_History_names_the_person()
    {
        // A5 (e): invite, address in use, send again, a failed send (502), withdraw, invite again, accept, deactivate.
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var local = "quill.privacy" + Guid.NewGuid().ToString("N")[..8];
        // A mail domain of its own (people data encryption Task 3: no part of an address in any text, the domain included).
        var domain = "mail-" + Guid.NewGuid().ToString("N")[..10] + ".example.com";
        var address = local + "@" + domain;
        const string name = "Quill Privacy";
        var answers = new List<Answer>();
        async Task<Answer> Keep(HttpStatusCode expected, Task<Answer> call, string? type = null)
        {
            var answer = await ExpectAsync(expected, call, type);
            answers.Add(answer);
            return answer;
        }

        var id = (await Keep(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(address, name, false, Assignment(d.Main, d.Roles["Salesperson"])))))
            .Body.GetProperty("person").GetProperty("id").GetGuid();
        await Keep(HttpStatusCode.Conflict, InviteAsync(admin.Client, InviteBody(address.ToUpperInvariant(), name, false, Assignment(d.Main, d.Roles["Salesperson"]))),
            "person-address-in-use");
        await Keep(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        _emails.Fail = true;
        try
        {
            await Keep(HttpStatusCode.BadGateway, SendInvitationAsync(admin.Client, id), "invite-email-failed");
        }
        finally
        {
            _emails.Fail = false;
        }
        await Keep(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));
        await Keep(HttpStatusCode.NoContent, SendInvitationAsync(admin.Client, id));
        await Keep(HttpStatusCode.NoContent, AcceptAsync(TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address))));
        await Keep(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, id));
        var history = await Keep(HttpStatusCode.OK, SendAsync(admin.Client, HttpMethod.Get, "/api/admin/history?take=200"));

        // The invitation, send again and invite again were sent; the failed send's link (made, then refused by the provider) counts too.
        var tokens = _api.Emails.Sent.Concat(_emails.Failed).Where(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase))
            .Select(e => TokenOf(e.Link)).ToList();
        Assert.Equal(4, tokens.Count);
        Assert.Single(_emails.Failed, e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));
        // Problem bodies (a successful answer shows the dealer their own person, address and name included, by design), History and every
        // captured log line.
        var problems = answers.Where(a => (int)a.Status >= 400).ToList();
        Assert.Equal(2, problems.Count);
        var texts = problems.Select(a => a.Body.GetRawText()).Append(history.Body.GetRawText())
            .Concat(_api.Logs.Entries.Select(e => e.AllText)).ToList();
        // History names the person in its person field, by design; nowhere else does the name appear.
        var withoutNames = System.Text.RegularExpressions.Regex.Replace(history.Body.GetRawText(), "\"personName\":\"[^\"]*\"", "");
        Assert.Contains(name, history.Body.GetRawText(), StringComparison.Ordinal);
        texts.Remove(history.Body.GetRawText());
        texts.Add(withoutNames);
        for (var i = 0; i < texts.Count; i++)
        {
            var text = texts[i];
            // The messages name what was found and where, never the value.
            Assert.False(text.Contains(local, StringComparison.OrdinalIgnoreCase), $"Text {i} of {texts.Count} holds the address's local part.");
            Assert.False(text.Contains(domain, StringComparison.OrdinalIgnoreCase), $"Text {i} of {texts.Count} holds the address's mail domain.");
            Assert.False(text.Contains("Quill", StringComparison.OrdinalIgnoreCase), $"Text {i} of {texts.Count} holds the name.");
            Assert.False(tokens.Any(t => text.Contains(t, StringComparison.Ordinal)), $"Text {i} of {texts.Count} holds a token.");
            // A link's query (EF's command log names the @RawToken parameter, with its value hidden, which is not a link).
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, "[?&]token=", System.Text.RegularExpressions.RegexOptions.IgnoreCase),
                $"Text {i} of {texts.Count} holds a link with a token.");
        }

        // Every change-log row of the run (entity rows included): no part of the address, no name, no token.
        var rows = await AuditAsync(d.TenantId);
        Assert.Contains(rows, r => r.EntityType == "User" && r.EntityId == id && r.Action == "Insert");
        foreach (var row in rows)
        {
            var json = (row.BeforeJson ?? "") + (row.AfterJson ?? "");
            Assert.False(json.Contains(local, StringComparison.OrdinalIgnoreCase), $"The {row.Action} row of {row.EntityType} holds the address's local part.");
            Assert.False(json.Contains(domain, StringComparison.OrdinalIgnoreCase), $"The {row.Action} row of {row.EntityType} holds the mail domain.");
            Assert.False(json.Contains("Quill", StringComparison.OrdinalIgnoreCase), $"The {row.Action} row of {row.EntityType} holds the name.");
            Assert.False(tokens.Any(t => json.Contains(t, StringComparison.Ordinal)), $"The {row.Action} row of {row.EntityType} holds a token.");
        }
    }

    [Fact]
    public async Task While_an_invitation_email_hangs_another_administrators_People_write_completes()
    {
        // A5 (f): the lock is not held across the send.
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var bea = await AdministratorAsync(d, "Bea Admin");
        var sam = await PersonAsync(d, "Sam Sales", ("Salesperson", [d.Main]));
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _emails.Hang = hang;
        Task<Answer> invite;
        try
        {
            invite = InviteAsync(admin.Client, InviteBody(NewAddress("han"), "Han Example", false, Assignment(d.Main, d.Roles["Salesperson"])));
            await _emails.Hanging.Task.WaitAsync(TimeSpan.FromSeconds(30));
            _emails.Hang = null;

            // Bounds, not waits: the lock's own timeout is 10 s, after which a held lock would answer 503.
            await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(bea.Client, sam.UserId).WaitAsync(TimeSpan.FromSeconds(30)));
            await ExpectAsync(HttpStatusCode.Created,
                InviteAsync(bea.Client, InviteBody(NewAddress("bee"), "Bee Example", false, Assignment(d.Main, d.Roles["Salesperson"]))).WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(invite.IsCompleted);
        }
        finally
        {
            hang.TrySetResult();
        }
        await ExpectAsync(HttpStatusCode.Created, invite);
        Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, sam.UserId))!.Status);
    }

    // ---------------------------------------------------------------- final review B: pendingAdministrators on the staff dealer read

    private static async Task<List<JsonElement>> PendingAdministratorsAsync(HttpClient op, Guid tenantId)
    {
        var dealer = await ExpectAsync(HttpStatusCode.OK, SendAsync(op, HttpMethod.Get, $"/ops/tenants/{tenantId}"));
        return [.. dealer.Body.GetProperty("pendingAdministrators").EnumerateArray()];
    }

    private static string[] Pending(List<JsonElement> rows) =>
        [.. rows.Select(r => $"{r.GetProperty("userId").GetGuid()} {r.GetProperty("displayName").GetString()}")];

    [Fact]
    public async Task Staff_see_the_administrators_still_to_accept_by_id_and_name_until_they_join_or_are_withdrawn()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var alexAddress = NewAddress("alex");
        var alex = await InvitedAsync(admin.Client, d, alexAddress, "Alex Pending", administrator: true);
        var bo = await InvitedAsync(admin.Client, d, name: "Bo Pending", administrator: true);
        var cy = await InvitedAsync(admin.Client, d, name: "Cy Pending", administrator: true);
        // Not administrators, or not at every store: never listed.
        await InvitedAsync(admin.Client, d, name: "Sal Seller");
        var half = await ExpectAsync(HttpStatusCode.Created, InviteAsync(admin.Client, InviteBody(NewAddress("half"), "Hal Half", false,
            Assignment(d.Main, d.Roles["Salesperson"]))));
        await AssignAsync(d.TenantId, half.Body.GetProperty("person").GetProperty("id").GetGuid(), d.Roles["GroupAdmin"], d.Main);
        // Another dealership's administrator still to accept.
        var other = await DealershipAsync();
        var elsewhere = await InvitedAsync((await AdministratorAsync(other, "Oda Elsewhere")).Client, other, name: "Eli Elsewhere", administrator: true);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

        var rows = await PendingAdministratorsAsync(op.Client, d.TenantId);
        Assert.Equal([$"{alex} Alex Pending", $"{bo} Bo Pending", $"{cy} Cy Pending"], Pending(rows));
        Assert.All(rows, r => Assert.Equal(["displayName", "userId"], r.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        var raw = (await ExpectAsync(HttpStatusCode.OK, SendAsync(op.Client, HttpMethod.Get, $"/ops/tenants/{d.TenantId}"))).Body.GetRawText();
        Assert.DoesNotContain("@example.com", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(elsewhere.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([$"{elsewhere} Eli Elsewhere"], Pending(await PendingAdministratorsAsync(op.Client, other.TenantId)));

        // Alex accepts; Bo's invitation is withdrawn; staff send Cy's again (Cy stays listed).
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, alexAddress))));
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, bo));
        await ExpectAsync(HttpStatusCode.NoContent, StaffResendAsync(op.Client, d.TenantId, cy));
        Assert.Equal([$"{cy} Cy Pending"], Pending(await PendingAdministratorsAsync(op.Client, d.TenantId)));

        // Alex, who joined, deactivated: still not listed. A dealership with none: an empty list.
        await ExpectAsync(HttpStatusCode.NoContent, DeactivateAsync(admin.Client, alex));
        Assert.Equal([$"{cy} Cy Pending"], Pending(await PendingAdministratorsAsync(op.Client, d.TenantId)));
        var none = await DealershipAsync();
        Assert.Empty(await PendingAdministratorsAsync(op.Client, none.TenantId));
    }

    /// <summary>A role made outside the templates (as the CRM tests' grants do), assigned at <paramref name="rooftop"/>.</summary>
    private async Task CustomRoleAsync(Guid tenantId, Guid userId, Guid rooftop)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        var role = new Role { TenantId = tenantId, Name = "Custom " + Guid.NewGuid().ToString("N")[..8] };
        db.Add(role);
        db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = role.Id });
        await db.SaveChangesAsync();
    }
}
