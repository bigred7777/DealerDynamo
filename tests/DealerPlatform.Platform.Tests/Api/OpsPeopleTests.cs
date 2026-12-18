using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Security.People;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Account recovery Task 2 (spec R1 to R3, R5 to R10): the staff console's people operations under <c>/ops/tenants/{tenantId}</c>: the list
/// (id, name, state, administrator, joined only), making an Active person an administrator, inviting a new administrator, resetting a person's
/// two-factor; each with a required reason, audited with the operator and the reason, shown in the dealer's History as "DealerDynamo staff".
/// Also the staff re-send's move onto the shared People runner (Closed refused, deadlock retried). Names and addresses are made up.
/// </summary>
[Collection("platform")]
public sealed class OpsPeopleTests : IAsyncLifetime
{
    private const string Errors = "https://dealer-platform/errors/";
    private const string ImpersonateHeader = "X-Impersonate-Tenant";
    private const string Reason = "Dealer called support: their only administrator left (ticket 4521)";
    private const string StaffActor = "DealerDynamo staff";

    private readonly PlatformFixture _platform;
    private readonly SwitchableEmailSender _emails;
    private readonly ApiFactory _api;

    public OpsPeopleTests(PlatformFixture platform)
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

        public readonly System.Collections.Concurrent.ConcurrentQueue<AccountEmail> Failed = new();

        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            if (Fail)
            {
                Failed.Enqueue(email);
                throw new AccountEmailSendException("sendgrid-timeout");
            }
            await inner.SendAsync(email, ct);
        }
    }

    private sealed record Dealership(Guid TenantId, Guid Main, Guid Annex, IReadOnlyDictionary<string, Guid> Roles);

    /// <summary>A dealership with two stores and (unless <paramref name="roles"/> is false) its template roles.</summary>
    private async Task<Dealership> DealershipAsync(bool roles = true)
    {
        var (tenantId, main) = await TestData.SeedTenantAsync(Sql, "Staff people " + Guid.NewGuid().ToString("N")[..10]);
        var annex = Guid.NewGuid();
        await using var db = TenantScope.Create(Sql, tenantId);
        db.Add(new Rooftop { Id = annex, TenantId = tenantId, Name = "Annex", DealerCode = "A-" + annex.ToString("N")[..8] });
        await db.SaveChangesAsync();
        if (roles)
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
        var ids = await db.Set<Role>().AsNoTracking().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, r => r.Id);
        return new Dealership(tenantId, main, annex, ids);
    }

    private async Task AssignAsync(Guid tenantId, Guid userId, Guid roleId, params Guid[] rooftops)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        foreach (var rooftop in rooftops)
            db.Add(new UserRooftopRole { TenantId = tenantId, UserId = userId, RooftopId = rooftop, RoleId = roleId });
        await db.SaveChangesAsync();
    }

    /// <summary>A person who joined, signed in, with Salesperson at the main store.</summary>
    private async Task<SignedInUser> PersonAsync(Dealership d, string name)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: name);
        await AssignAsync(d.TenantId, user.UserId, d.Roles["Salesperson"], d.Main);
        return user;
    }

    private async Task<SignedInUser> AdministratorAsync(Dealership d, string name = "Ada Admin")
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: name);
        await AssignAsync(d.TenantId, user.UserId, d.Roles["GroupAdmin"], d.Main, d.Annex);
        return user;
    }

    /// <summary>A person who has not joined (Invited), as an administrator or with Salesperson at the main store.</summary>
    private async Task<(Guid UserId, string Email)> InvitedAsync(Dealership d, string name, bool administrator = false)
    {
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: name);
        if (administrator)
            await AssignAsync(d.TenantId, userId, d.Roles["GroupAdmin"], d.Main, d.Annex);
        else
            await AssignAsync(d.TenantId, userId, d.Roles["Salesperson"], d.Main);
        return (userId, email);
    }

    private Task SetStatusAsync(Dealership d, Guid userId, UserStatus status) => ChatTestUsers.SetStatusAsync(Sql, d.TenantId, userId, status);

    private Task<Operator> OperatorAsync() => OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);

    private static string NewAddress(string who) => $"{who}.{Guid.NewGuid():N}@example.com";

    private sealed record Answer(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)
    {
        public string? Type => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;

        public string[] ErrorFields => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("errors", out var e)
            ? [.. e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)]
            : [];
    }

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null || method != HttpMethod.Get)
            request.Content = JsonContent.Create(body ?? new { });
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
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

    private static Task<Answer> ListAsync(HttpClient client, Guid tenantId, Guid? impersonate = null) =>
        SendAsync(client, HttpMethod.Get, $"/ops/tenants/{tenantId}/people", impersonate: impersonate);

    private static Task<Answer> MakeAdministratorAsync(HttpClient client, Guid tenantId, Guid userId, object? body = null, Guid? impersonate = null) =>
        SendAsync(client, HttpMethod.Post, $"/ops/tenants/{tenantId}/people/{userId}/administrator", body ?? new { reason = Reason }, impersonate);

    private static Task<Answer> InviteAdministratorAsync(HttpClient client, Guid tenantId, object body, Guid? impersonate = null) =>
        SendAsync(client, HttpMethod.Post, $"/ops/tenants/{tenantId}/administrators", body, impersonate);

    private static object InviteBody(string email, string displayName = "Nia New", string? reason = Reason) => new { email, displayName, reason };

    private static Task<Answer> ResetAsync(HttpClient client, Guid tenantId, Guid userId, object? body = null, Guid? impersonate = null) =>
        SendAsync(client, HttpMethod.Post, $"/ops/tenants/{tenantId}/people/{userId}/two-factor-reset", body ?? new { reason = Reason }, impersonate);

    private static Task<Answer> StaffResendAsync(HttpClient client, Guid tenantId, Guid userId, Guid? impersonate = null) =>
        SendAsync(client, HttpMethod.Post, $"/ops/tenants/{tenantId}/users/{userId}/invite", impersonate: impersonate);

    /// <summary>A request whose body is sent exactly as given (null: no content at all), for bodies the server cannot read.</summary>
    private static async Task<Answer> RawSendAsync(HttpClient client, HttpMethod method, string path, string? json, Guid? impersonate = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (json is not null)
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        if (impersonate is { } t)
            request.Headers.Add(ImpersonateHeader, t.ToString());
        var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone(), response);
    }

    private static Task<Answer> DealerResetAsync(HttpClient client, Guid userId) =>
        SendAsync(client, HttpMethod.Post, $"/api/admin/people/{userId}/two-factor-reset");

    private static Task<Answer> DealerInviteAsync(HttpClient client, Dealership d, string email, string name = "Sal Seller") =>
        SendAsync(client, HttpMethod.Post, "/api/admin/people",
            new { email, displayName = name, administrator = false, assignments = new[] { new { rooftopId = d.Main, roleIds = new[] { d.Roles["Salesperson"] } } } });

    private static Task<Answer> CloseAsync(Operator op, Guid tenantId) =>
        ExpectAsync(HttpStatusCode.NoContent, SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{tenantId}/status", new { status = "Closed", reason = "Contract ended" }));

    /// <summary>A make-administrator answer: 200 with exactly <c>noticeSent</c> and <c>alreadyAdministrator</c>.</summary>
    private static async Task<(bool NoticeSent, bool AlreadyAdministrator)> MadeAsync(Task<Answer> call)
    {
        var body = (await ExpectAsync(HttpStatusCode.OK, call)).Body;
        Assert.Equal(["alreadyAdministrator", "noticeSent"], body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        return (body.GetProperty("noticeSent").GetBoolean(), body.GetProperty("alreadyAdministrator").GetBoolean());
    }

    private static async Task<bool> NoticeSentAsync(Task<Answer> call) =>
        (await ExpectAsync(HttpStatusCode.OK, call)).Body.GetProperty("noticeSent").GetBoolean();

    /// <summary>A list row as "id name state admin|- joined|-".</summary>
    private static string[] Rows(JsonElement list) =>
    [
        .. list.EnumerateArray().Select(p =>
            $"{p.GetProperty("userId").GetGuid()} {p.GetProperty("displayName").GetString()} {p.GetProperty("state").GetString()} "
            + $"{(p.GetProperty("isAdministrator").GetBoolean() ? "admin" : "-")} {(p.GetProperty("joined").GetBoolean() ? "joined" : "-")}"),
    ];

    private async Task<User?> UserAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.Set<User>().AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId);
    }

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

    private sealed record AuditRow(
        string EntityType, Guid EntityId, string Action, string? AfterJson, Guid? UserId, string? ActorTier, string? Reason, string? OperatorSubject);

    /// <summary>
    /// Every audit row of the dealership, oldest first (as the database owner, so every column is read). A change's rows can share a time to
    /// the millisecond: its Ops: row is put after its other rows.
    /// </summary>
    private async Task<List<AuditRow>> AuditAsync(Guid tenantId)
    {
        await using var connection = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var rows = await Db.QueryAsync(connection,
            "SELECT EntityType, EntityId, Action, AfterJson, UserId, ActorTier, Reason, OperatorSubject FROM platform.AuditLog WHERE TenantId = @t ORDER BY At, CreatedAt, CASE WHEN Action LIKE N'Ops:%' THEN 1 ELSE 0 END",
            ("@t", tenantId));
        return [.. rows.Select(r => new AuditRow((string)r[0]!, (Guid)r[1]!, (string)r[2]!, (string?)r[3], (Guid?)r[4], (string?)r[5], (string?)r[6], (string?)r[7]))];
    }

    /// <summary>The People: and Ops: actions of the dealership's audit rows (the entity rows left out), oldest first.</summary>
    private async Task<string[]> ActionsAsync(Guid tenantId) =>
        [.. (await AuditAsync(tenantId)).Where(a => a.Action.StartsWith("People:", StringComparison.Ordinal) || a.Action.StartsWith("Ops:", StringComparison.Ordinal))
            .Select(a => a.Action)];

    private int NoticesTo(string address) =>
        _api.Emails.Sent.Count(e => e.Kind == AccountEmailKind.SecurityNotice && string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));

    private int EmailsTo(string address) => _api.Emails.Sent.Count(e => string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));

    private static string TokenOf(string? link) => QueryHelpers.ParseQuery(new Uri(link!).Query)["token"].ToString();

    private async Task<Answer> AcceptAsync(string token)
    {
        var invitee = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(invitee);
        return await SendAsync(invitee, HttpMethod.Post, "/api/account/invites/accept", new { token, password = TestSignIn.Password });
    }

    private async Task<Guid> AccountIdAsync(Guid tenantId, Guid userId) =>
        Guid.Parse((await UserAsync(tenantId, userId))!.IdentityProviderSubject!);

    /// <summary>Everything a reset may change on the account, read as the database owner: two-factor, both stamps, password, token rows.</summary>
    private async Task<string> AccountStateAsync(Guid accountId)
    {
        var row = (await Db.QueryAsync(Sql.AdminConnectionString, """
            SELECT a.TwoFactorEnabled, a.SecurityStamp, a.ConcurrencyStamp, a.PasswordHash, a.AccessFailedCount,
                   (SELECT STRING_AGG(t.LoginProvider + N'/' + t.Name, N',') WITHIN GROUP (ORDER BY t.LoginProvider, t.Name)
                    FROM [identity].AccountToken t WHERE t.UserId = a.Id)
            FROM [identity].Account a WHERE a.Id = @a
            """, ("@a", accountId))).Single();
        return string.Join("|", row.Select(v => v?.ToString() ?? "null"));
    }

    /// <summary>What a refused write must leave as it was: the person's account and roles, and how many people the dealership has.</summary>
    private async Task<string> StateAsync(Dealership d, Guid userId, Guid accountId) =>
        string.Join(" ; ", await AccountStateAsync(accountId), string.Join(",", await AssignmentsAsync(d.TenantId, userId)), await UserCountAsync(d.TenantId));

    private async Task<T> WithUsersAsync<T>(Func<UserManager<IdentityAccount>, Task<T>> work)
    {
        await using var scope = _api.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>());
    }

    private sealed class PeopleLockHolder(SqlConnection connection, SqlTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>Holds the dealership's People lock on a connection of its own until disposed (rolled back).</summary>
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

    // ---------------------------------------------------------------- the list

    [Fact]
    public async Task The_list_holds_every_person_of_that_dealership_only_by_name_with_id_name_state_administrator_and_joined_only()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d, "Ada Admin");
        var sam = await PersonAsync(d, "Sam Sales");
        var (ivy, _) = await InvitedAsync(d, "Ivy Invited", administrator: true);
        var (wes, _) = await InvitedAsync(d, "Wes Withdrawn");
        await SetStatusAsync(d, wes, UserStatus.Disabled);
        var joe = await PersonAsync(d, "Joe Gone");
        await SetStatusAsync(d, joe.UserId, UserStatus.Disabled);
        var other = await DealershipAsync();
        var oda = await AdministratorAsync(other, "Oda Elsewhere");
        var (eli, _) = await InvitedAsync(other, "Eli Elsewhere");
        var op = await OperatorAsync();

        var list = await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId));
        Assert.Equal(
        [
            $"{ada.UserId} Ada Admin Active admin joined",
            $"{ivy} Ivy Invited Invited admin -",
            $"{joe.UserId} Joe Gone Deactivated - joined",
            $"{sam.UserId} Sam Sales Active - joined",
            $"{wes} Wes Withdrawn Deactivated - -",
        ], Rows(list.Body));
        Assert.All(list.Body.EnumerateArray(), p => Assert.Equal(["displayName", "isAdministrator", "joined", "state", "userId"],
            p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        // No address and no role, and nothing of the other dealership.
        var raw = list.Body.GetRawText();
        Assert.DoesNotContain("@", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("Salesperson", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("roles", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(oda.UserId.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(eli.ToString(), raw, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([$"{eli} Eli Elsewhere Invited - -", $"{oda.UserId} Oda Elsewhere Active admin joined"],
            Rows((await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, other.TenantId))).Body));

        // Unknown dealer: 404. A Closed dealer is still read, and reading writes nothing.
        await ExpectAsync(HttpStatusCode.NotFound, ListAsync(op.Client, Guid.NewGuid()), "not-found");
        await CloseAsync(op, d.TenantId);
        Assert.Equal(5, (await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId))).Body.GetArrayLength());
        Assert.Equal(["Ops:SetTenantStatus"], await ActionsAsync(d.TenantId));
    }

    // ---------------------------------------------------------------- make administrator

    [Fact]
    public async Task Making_an_active_person_an_administrator_adds_group_admin_at_every_store_keeps_their_roles_tells_them_and_applies_at_once()
    {
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var op = await OperatorAsync();
        // Sam's cached permissions say "not an administrator" when the change is made.
        await ExpectAsync(HttpStatusCode.Forbidden, SendAsync(sam.Client, HttpMethod.Get, "/api/admin/people"));

        Assert.Equal((true, false), await MadeAsync(MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId)));

        Assert.Equal(Expected((d.Main, d.Roles["Salesperson"]), (d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])),
            await AssignmentsAsync(d.TenantId, sam.UserId));
        var notice = Assert.Single(_api.Emails.Sent, e => e.Kind == AccountEmailKind.SecurityNotice);
        Assert.Equal((sam.Email, SecurityNoticeKind.MadeAdministrator, (string?)null), (notice.To, notice.Notice!.Value, notice.Link));
        await ExpectAsync(HttpStatusCode.OK, SendAsync(sam.Client, HttpMethod.Get, "/api/admin/people"));
        Assert.Contains($"{sam.UserId} Sam Sales Active admin joined", Rows((await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId))).Body));

        // A person who holds Group Admin at one store only gets the other; a failed notice leaves the change standing and is not retried.
        var pat = await PersonAsync(d, "Pat Partial");
        await AssignAsync(d.TenantId, pat.UserId, d.Roles["GroupAdmin"], d.Main);
        _emails.Fail = true;
        try
        {
            Assert.Equal((false, false), await MadeAsync(MakeAdministratorAsync(op.Client, d.TenantId, pat.UserId)));
        }
        finally
        {
            _emails.Fail = false;
        }
        Assert.Equal(Expected((d.Main, d.Roles["Salesperson"]), (d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])),
            await AssignmentsAsync(d.TenantId, pat.UserId));
        Assert.Single(_emails.Failed);
        Assert.Equal(0, NoticesTo(pat.Email));
        Assert.Equal(["People:MadeAdministrator", "Ops:MakeAdministrator", "People:MadeAdministrator", "Ops:MakeAdministrator"], await ActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task Making_someone_an_administrator_is_refused_unless_they_are_active_and_of_that_dealership_and_nothing_changes()
    {
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var (ivy, ivyAddress) = await InvitedAsync(d, "Ivy Invited");
        var (wes, wesAddress) = await InvitedAsync(d, "Wes Withdrawn");
        await SetStatusAsync(d, wes, UserStatus.Disabled);
        var joe = await PersonAsync(d, "Joe Gone");
        await SetStatusAsync(d, joe.UserId, UserStatus.Disabled);
        var other = await DealershipAsync();
        var oli = await PersonAsync(other, "Oli Other");
        var op = await OperatorAsync();
        var before = new[] { await AssignmentsAsync(d.TenantId, ivy), await AssignmentsAsync(d.TenantId, wes), await AssignmentsAsync(d.TenantId, joe.UserId) };

        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, ivy), "person-not-active");
        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, wes), "person-not-active");
        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, joe.UserId), "person-not-active");
        await ExpectAsync(HttpStatusCode.NotFound, MakeAdministratorAsync(op.Client, d.TenantId, Guid.NewGuid()), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, MakeAdministratorAsync(op.Client, d.TenantId, oli.UserId), "not-found");
        var oliBefore = await AssignmentsAsync(other.TenantId, oli.UserId);

        Assert.Equal(before, new[] { await AssignmentsAsync(d.TenantId, ivy), await AssignmentsAsync(d.TenantId, wes), await AssignmentsAsync(d.TenantId, joe.UserId) });
        Assert.Equal(oliBefore, await AssignmentsAsync(other.TenantId, oli.UserId));
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Empty(await ActionsAsync(other.TenantId));
        Assert.Equal(0, NoticesTo(ivyAddress) + NoticesTo(wesAddress) + NoticesTo(joe.Email) + NoticesTo(oli.Email));
    }

    [Fact]
    public async Task Making_an_administrator_of_an_administrator_answers_ok_and_changes_records_and_sends_nothing()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var op = await OperatorAsync();
        var audit = (await AuditAsync(d.TenantId)).Count;

        Assert.Equal((false, true), await MadeAsync(MakeAdministratorAsync(op.Client, d.TenantId, ada.UserId)));

        Assert.Equal(Expected((d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])), await AssignmentsAsync(d.TenantId, ada.UserId));
        Assert.Equal(audit, (await AuditAsync(d.TenantId)).Count);
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Equal(0, NoticesTo(ada.Email));
    }

    [Fact]
    public async Task A_dealership_without_an_administrator_role_answers_409_and_nothing_changes()
    {
        var d = await DealershipAsync(roles: false);
        var nia = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: "Nia Norole");
        var op = await OperatorAsync();

        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, nia.UserId), "conflict");
        await ExpectAsync(HttpStatusCode.Conflict, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("nia"))), "conflict");

        Assert.Empty(await AssignmentsAsync(d.TenantId, nia.UserId));
        Assert.Equal(1, await UserCountAsync(d.TenantId));
        Assert.Empty(await ActionsAsync(d.TenantId));
    }

    // ---------------------------------------------------------------- invite an administrator

    [Fact]
    public async Task Inviting_an_administrator_creates_an_invited_person_with_group_admin_at_every_store_and_emails_a_link_they_can_accept()
    {
        var d = await DealershipAsync();
        var op = await OperatorAsync();
        var address = NewAddress("nia.new");

        var answer = await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody("  " + address + "  ", "  Nia New  ")));
        Assert.Null(answer.Response.Headers.Location);
        Assert.Equal(["invitationSent", "userId"], answer.Body.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.True(answer.Body.GetProperty("invitationSent").GetBoolean());
        var nia = answer.Body.GetProperty("userId").GetGuid();

        var user = await UserAsync(d.TenantId, nia);
        Person? read;
        await using (var db = TenantScope.Create(Sql, d.TenantId))
            read = await TestPeople.Directory(Sql).PersonOfAsync(db, nia, default);
        Assert.Equal((address, "Nia New", UserStatus.Invited, (string?)null), (read!.Email, read.DisplayName, user!.Status, user.IdentityProviderSubject));
        Assert.Equal(Expected((d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])), await AssignmentsAsync(d.TenantId, nia));
        Assert.Equal(1, EmailsTo(address));
        Assert.Equal(0, NoticesTo(address));
        var pending = (await ExpectAsync(HttpStatusCode.OK, SendAsync(op.Client, HttpMethod.Get, $"/ops/tenants/{d.TenantId}"))).Body.GetProperty("pendingAdministrators");
        Assert.Equal([nia], pending.EnumerateArray().Select(p => p.GetProperty("userId").GetGuid()));

        // The link works for seven days like the dealer's own invitations; accepted, Nia is an Active administrator.
        var expires = (DateTime)(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT ExpiresAt FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", nia)))!;
        Assert.InRange(expires - _api.Time.GetUtcNow().UtcDateTime, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(5), TimeSpan.FromDays(7) + TimeSpan.FromMinutes(5));
        await ExpectAsync(HttpStatusCode.NoContent, AcceptAsync(TokenOf(_api.Emails.LastLink(AccountEmailKind.Invite, address))));
        Assert.Equal([$"{nia} Nia New Active admin joined"], Rows((await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId))).Body));
        Assert.Equal(["People:Invited", "Ops:InviteAdministrator"], await ActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task An_invitation_follows_the_dealers_address_and_name_rules_and_a_bad_one_creates_nothing()
    {
        var d = await DealershipAsync();
        var op = await OperatorAsync();
        var people = await UserCountAsync(d.TenantId);

        Assert.Equal(["displayName", "email", "reason"],
            (await ExpectAsync(HttpStatusCode.BadRequest, InviteAdministratorAsync(op.Client, d.TenantId, new { }), "validation-failed")).ErrorFields);
        foreach (var bad in new[] { "two@at@example.com", "Nia <nia@example.com>", "nia@[192.0.2.1]", "nia@192.0.2.1", "nia @example.com", "nia@example.com.",
                     "\"nia\"@example.com", "nia​@example.com", new string('n', 250) + "@example.com" })
            Assert.Equal(["email"], (await ExpectAsync(HttpStatusCode.BadRequest,
                InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(bad)), "validation-failed")).ErrorFields);
        foreach (var bad in new[] { "   ", new string('N', 101), "Nia​New", "Nia‮New", "Nia\nNew" })
            Assert.Equal(["displayName"], (await ExpectAsync(HttpStatusCode.BadRequest,
                InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("nia"), bad)), "validation-failed")).ErrorFields);

        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Empty(_api.Emails.Sent);
        Assert.Empty(await ActionsAsync(d.TenantId));

        // The joiners a Persian or Indic name needs are kept, as in the dealer's invite.
        await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("mina"), "Mi‌na")));
    }

    [Fact]
    public async Task An_address_already_used_in_the_dealership_is_refused_naming_nobody_and_one_used_elsewhere_is_not()
    {
        var d = await DealershipAsync();
        var sam = await PersonAsync(d, "Sam Sales");
        var other = await DealershipAsync();
        var oli = await PersonAsync(other, "Oli Other");
        var op = await OperatorAsync();
        var people = await UserCountAsync(d.TenantId);

        var refused = await ExpectAsync(HttpStatusCode.Conflict,
            InviteAdministratorAsync(op.Client, d.TenantId, InviteBody("  " + sam.Email.ToUpperInvariant() + " ")), "person-address-in-use");
        // Final fix S10: staff typed the address, so the refusal names nobody (the dealer's own refusal still carries personId).
        Assert.False(refused.Body.TryGetProperty("personId", out _), refused.Body.GetRawText());
        Assert.DoesNotContain(sam.UserId.ToString(), refused.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Equal(0, EmailsTo(sam.Email));
        Assert.Empty(await ActionsAsync(d.TenantId));

        await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(oli.Email)));
    }

    [Fact]
    public async Task A_failed_invitation_email_answers_201_not_sent_and_the_invitation_stands_without_logging_the_address()
    {
        var d = await DealershipAsync();
        var op = await OperatorAsync();
        var address = NewAddress("fay");
        _emails.Fail = true;
        Answer answer;
        try
        {
            answer = await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(address, "Fay Failed")));
        }
        finally
        {
            _emails.Fail = false;
        }
        Assert.False(answer.Body.GetProperty("invitationSent").GetBoolean());
        var fay = answer.Body.GetProperty("userId").GetGuid();
        Assert.Equal(UserStatus.Invited, (await UserAsync(d.TenantId, fay))!.Status);
        Assert.Equal(["People:Invited", "Ops:InviteAdministrator"], await ActionsAsync(d.TenantId));
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(address, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(_api.Logs.Entries, e => e.Level == LogLevel.Error && e.AllText.Contains(fay.ToString(), StringComparison.OrdinalIgnoreCase));

        // Staff send it again.
        await ExpectAsync(HttpStatusCode.NoContent, StaffResendAsync(op.Client, d.TenantId, fay));
        Assert.Equal(1, EmailsTo(address));
    }

    [Fact]
    public async Task Staff_invitations_never_count_toward_the_dealers_hourly_invitation_limit()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var op = await OperatorAsync();
        for (var i = 0; i < 3; i++)
            await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("staff" + i), "Staff Invite " + i)));

        // The dealer still has all twenty of their hour.
        for (var i = 0; i < PeopleInvitationLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.Created, DealerInviteAsync(ada.Client, d, NewAddress("dealer" + i), "Dealer Invite " + i));
        await ExpectAsync(HttpStatusCode.TooManyRequests, DealerInviteAsync(ada.Client, d, NewAddress("late")), "rate-limited");

        // And staff are not held back by the dealer's spent limit.
        await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("staff-late"), "Staff Late")));
    }

    // ---------------------------------------------------------------- reset two-factor

    [Fact]
    public async Task A_staff_reset_resets_the_account_tells_the_person_and_a_session_opened_before_it_cannot_enrol()
    {
        var d = await DealershipAsync();
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d.TenantId, sam.UserId);
        var op = await OperatorAsync();
        var passwordBefore = await WithUsersAsync(async users => (await users.FindByIdAsync(accountId.ToString()))!.PasswordHash);
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/me")).StatusCode);

        Assert.True(await NoticeSentAsync(ResetAsync(op.Client, d.TenantId, sam.UserId)));

        await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            Assert.False(account.TwoFactorEnabled);
            Assert.Null(await users.GetAuthenticatorKeyAsync(account));
            Assert.Equal(0, await users.CountRecoveryCodesAsync(account));
            Assert.Equal(passwordBefore, account.PasswordHash);
            Assert.True(await users.CheckPasswordAsync(account, sam.Password));
            return 0;
        });
        var notice = Assert.Single(_api.Emails.Sent, e => e.Kind == AccountEmailKind.SecurityNotice);
        Assert.Equal((sam.Email, SecurityNoticeKind.TwoFactorReset, (string?)null), (notice.To, notice.Notice!.Value, notice.Link));

        // The session Sam opened before the reset cannot enrol a new authenticator (the Task 1 rule, through the staff route).
        var key = await sam.Client.GetAsync("/api/account/authenticator");
        Assert.Equal(HttpStatusCode.Unauthorized, key.StatusCode);
        Assert.DoesNotContain("sharedKey", await key.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sam.Client.GetAsync("/api/me")).StatusCode);
        Assert.True((await TestSignIn.LoginAsync(_api.NewClient(), sam.Email, sam.Password)).MfaEnrollmentRequired);

        // A deactivated person who joined may be reset too.
        var joe = await PersonAsync(d, "Joe Gone");
        await SetStatusAsync(d, joe.UserId, UserStatus.Disabled);
        Assert.True(await NoticeSentAsync(ResetAsync(op.Client, d.TenantId, joe.UserId)));
        Assert.Equal(["People:TwoFactorReset", "Ops:ResetTwoFactor", "People:TwoFactorReset", "Ops:ResetTwoFactor"], await ActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task A_staff_reset_is_refused_for_people_who_have_not_joined_unknown_or_other_dealerships_ids_operator_accounts_and_broken_links()
    {
        var d = await DealershipAsync();
        var (ivy, _) = await InvitedAsync(d, "Ivy Invited");
        var (wes, _) = await InvitedAsync(d, "Wes Withdrawn");
        await SetStatusAsync(d, wes, UserStatus.Disabled);
        var sam = await PersonAsync(d, "Sam Sales");
        var samAccount = await AccountIdAsync(d.TenantId, sam.UserId);
        var other = await DealershipAsync();
        var oli = await PersonAsync(other, "Oli Other");
        var oliAccount = await AccountIdAsync(other.TenantId, oli.UserId);
        var op = await OperatorAsync();
        var samBefore = await AccountStateAsync(samAccount);
        var oliBefore = await AccountStateAsync(oliAccount);

        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, ivy), "person-not-joined");
        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, wes), "person-not-joined");
        await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(op.Client, d.TenantId, Guid.NewGuid()), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(op.Client, d.TenantId, oli.UserId), "not-found");

        // Sam's account made an operator's: refused, nothing changed.
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 1 WHERE Id = @a", ("@a", samAccount));
        try
        {
            var refused = await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, sam.UserId), "person-not-joined");
            Assert.DoesNotContain(samAccount.ToString(), refused.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 0 WHERE Id = @a", ("@a", samAccount));
        }
        // Sam's link routed to another person: refused, nothing changed.
        var subject = samAccount.ToString("D");
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.IdentityRoute SET UserId = @x WHERE IdentityProviderSubject = @s",
            ("@x", Guid.NewGuid()), ("@s", subject));
        try
        {
            await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, sam.UserId), "person-not-joined");
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.IdentityRoute SET UserId = @u WHERE IdentityProviderSubject = @s",
                ("@u", sam.UserId), ("@s", subject));
        }

        Assert.Equal(samBefore, await AccountStateAsync(samAccount));
        Assert.Equal(oliBefore, await AccountStateAsync(oliAccount));
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Empty(await ActionsAsync(other.TenantId));
        Assert.DoesNotContain(_api.Emails.Sent, e => e.Kind == AccountEmailKind.SecurityNotice);
        var logged = _api.Logs.Entries.Where(e => e.Level == LogLevel.Error && e.Message.Contains("Two-factor reset", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, logged.Count);
        Assert.All(logged, e =>
        {
            Assert.Contains(sam.UserId.ToString(), e.AllText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(subject, e.AllText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(sam.Email, e.AllText, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task Staff_resets_count_toward_the_dealerships_ten_an_hour_with_the_dealers_and_refusals_never_count()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var (ivy, _) = await InvitedAsync(d, "Ivy Invited");
        var op = await OperatorAsync();

        for (var i = 0; i < PeopleResetLimit.Limit; i++)
        {
            await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, ivy), "person-not-joined");
            await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(op.Client, d.TenantId, Guid.NewGuid()), "not-found");
            await ExpectAsync(HttpStatusCode.OK, i % 2 == 0 ? ResetAsync(op.Client, d.TenantId, sam.UserId) : DealerResetAsync(ada.Client, sam.UserId));
        }

        var patAccount = await AccountIdAsync(d.TenantId, pat.UserId);
        var patBefore = await AccountStateAsync(patAccount);
        var refused = await ExpectAsync(HttpStatusCode.TooManyRequests, ResetAsync(op.Client, d.TenantId, pat.UserId), "rate-limited");
        Assert.True(int.Parse(refused.Response.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 3600);
        await ExpectAsync(HttpStatusCode.TooManyRequests, DealerResetAsync(ada.Client, pat.UserId), "rate-limited");
        Assert.Equal(patBefore, await AccountStateAsync(patAccount));
        Assert.Equal(0, NoticesTo(pat.Email));
        Assert.Equal(PeopleResetLimit.Limit, (await ActionsAsync(d.TenantId)).Count(a => a == "People:TwoFactorReset"));
    }

    [Fact]
    public async Task A_staff_reset_run_again_after_a_deadlock_is_counted_toward_the_limit_once()
    {
        var d = await DealershipAsync();
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var samAccount = await AccountIdAsync(d.TenantId, sam.UserId);
        var op = await OperatorAsync();

        // A second connection holds Sam's account row, then (deadlock priority HIGH) updates Sam's person row, which the reset holds
        // WITH (UPDLOCK): the reset, counted and waiting inside usp_ResetTwoFactor, is the deadlock victim and runs again.
        await using var other = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId);
        var spid = Convert.ToInt32(await Db.ScalarAsync(other, "SELECT @@SPID"), System.Globalization.CultureInfo.InvariantCulture);
        await using var tx = (SqlTransaction)await other.BeginTransactionAsync();
        async Task ExecAsync(string sql, params (string Name, object Value)[] args)
        {
            await using var command = other.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            foreach (var (name, value) in args)
                command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
        await ExecAsync("SET DEADLOCK_PRIORITY HIGH");
        await ExecAsync("UPDATE [identity].Account SET AccessFailedCount = AccessFailedCount WHERE Id = @a", ("@a", samAccount));

        var reset = ResetAsync(op.Client, d.TenantId, sam.UserId);
        await using (var watcher = await Db.OpenAsync(Sql.AdminConnectionString))
        {
            for (var i = 0; ; i++)
            {
                if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                    break;
                Assert.True(i < 600, "The staff reset never waited for the account row.");
                await Task.Delay(50);
            }
        }
        await ExecAsync("UPDATE platform.[User] SET DisplayName = DisplayName WHERE TenantId = @t AND Id = @u", ("@t", d.TenantId), ("@u", sam.UserId));
        await tx.CommitAsync();
        Assert.True(await NoticeSentAsync(reset));
        Assert.Equal(["People:TwoFactorReset", "Ops:ResetTwoFactor"], await ActionsAsync(d.TenantId));
        // Final fix S7: the reset really was the deadlock victim and ran again, exactly once; without this the limit check below would pass
        // with a broken guard whenever the deadlock did not happen.
        var retried = Assert.Single(_api.Logs.Entries, e => e.Message.StartsWith("People write of tenant", StringComparison.Ordinal));
        Assert.Equal((LogLevel.Information, (object?)d.TenantId, (object?)2),
            (retried.Level, retried.Values.Single(v => v.Key == "TenantId").Value, retried.Values.Single(v => v.Key == "Attempt").Value));

        // Counted once: nine more resets fit in the hour, and the next is refused.
        for (var i = 1; i < PeopleResetLimit.Limit; i++)
            await ExpectAsync(HttpStatusCode.OK, ResetAsync(op.Client, d.TenantId, pat.UserId));
        await ExpectAsync(HttpStatusCode.TooManyRequests, ResetAsync(op.Client, d.TenantId, pat.UserId), "rate-limited");
    }

    // ---------------------------------------------------------------- reason, audit, History

    [Fact]
    public async Task Every_write_needs_a_reason_of_1_to_500_characters_after_trimming()
    {
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d.TenantId, sam.UserId);
        var op = await OperatorAsync();
        var before = await StateAsync(d, sam.UserId, accountId);

        // Final fix S5: a reason of only invisible characters (zero-width space, BOM, joiners, controls) is no reason.
        foreach (var reason in new object?[] { null, "", "   ", new string('r', 501), "  " + new string('r', 501), "\u200B", " \u200B\uFEFF\u200D\u0007 \u2060 " })
        {
            var body = reason is null ? (object)new { } : new { reason };
            Assert.Equal(["reason"], (await ExpectAsync(HttpStatusCode.BadRequest, MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId, body), "validation-failed")).ErrorFields);
            Assert.Equal(["reason"], (await ExpectAsync(HttpStatusCode.BadRequest, ResetAsync(op.Client, d.TenantId, sam.UserId, body), "validation-failed")).ErrorFields);
            Assert.Equal(["reason"], (await ExpectAsync(HttpStatusCode.BadRequest,
                InviteAdministratorAsync(op.Client, d.TenantId, new { email = NewAddress("rae"), displayName = "Rae Reason", reason }), "validation-failed")).ErrorFields);
        }
        Assert.Equal(before, await StateAsync(d, sam.UserId, accountId));
        Assert.Empty(await ActionsAsync(d.TenantId));

        // 500 characters after trimming are kept, trimmed.
        var longest = new string('r', 500);
        await ExpectAsync(HttpStatusCode.OK, MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId, new { reason = "  " + longest + "  " }));
        Assert.Equal(longest, Assert.Single(await AuditAsync(d.TenantId), a => a.Action == "Ops:MakeAdministrator").Reason);
    }

    [Fact]
    public async Task Each_write_is_audited_with_the_operator_and_the_reason_and_History_shows_DealerDynamo_staff_with_neither()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var op = await OperatorAsync();
        var subject = op.AccountId.ToString("D");
        var niaAddress = NewAddress("nia");
        var start = (await AuditAsync(d.TenantId)).Count;

        await ExpectAsync(HttpStatusCode.OK, MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId));
        var nia = (await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(niaAddress, "Nia New"))))
            .Body.GetProperty("userId").GetGuid();
        await ExpectAsync(HttpStatusCode.OK, ResetAsync(op.Client, d.TenantId, pat.UserId));

        var rows = (await AuditAsync(d.TenantId)).Skip(start).ToList();
        // Every row of the three changes (the People rows, the Ops rows and the entity rows) names the operator and the Operator tier...
        Assert.All(rows, r => Assert.Equal(("Operator", subject, (Guid?)null), (r.ActorTier, r.OperatorSubject, r.UserId)));
        // ...and only the Ops rows keep the reason, with the operator in their JSON.
        var ops = rows.Where(r => r.Action.StartsWith("Ops:", StringComparison.Ordinal)).ToList();
        Assert.Equal([("Ops:MakeAdministrator", sam.UserId), ("Ops:InviteAdministrator", nia), ("Ops:ResetTwoFactor", pat.UserId)],
            ops.Select(r => (r.Action, r.EntityId)));
        Assert.All(ops, r =>
        {
            Assert.Equal(("User", Reason), (r.EntityType, r.Reason));
            Assert.Equal(subject, JsonDocument.Parse(r.AfterJson!).RootElement.GetProperty("Operator").GetString());
        });
        Assert.All(rows.Except(ops), r => Assert.Null(r.Reason));
        var people = rows.Where(r => r.Action.StartsWith("People:", StringComparison.Ordinal)).ToList();
        Assert.Equal([("People:MadeAdministrator", sam.UserId), ("People:Invited", nia), ("People:TwoFactorReset", pat.UserId)],
            people.Select(r => (r.Action, r.EntityId)));
        Assert.Null(people[0].AfterJson);
        Assert.True(JsonDocument.Parse(people[1].AfterJson!).RootElement.GetProperty("Administrator").GetBoolean());
        Assert.Null(people[2].AfterJson);

        // History: one entry per change, by DealerDynamo staff, in the existing sentences; never the reason or the operator.
        var history = await ExpectAsync(HttpStatusCode.OK, SendAsync(ada.Client, HttpMethod.Get, "/api/admin/history?take=200"));
        var entries = history.Body.EnumerateArray().Where(e => e.GetProperty("what").GetString() == "Person").ToList();
        Assert.Equal(["People:TwoFactorReset", "People:Invited", "People:MadeAdministrator"], entries.Select(e => e.GetProperty("action").GetString()));
        Assert.All(entries, e => Assert.Equal(StaffActor, e.GetProperty("actor").GetString()));
        Assert.Equal([pat.UserId, nia, sam.UserId], entries.Select(e => e.GetProperty("person").GetProperty("personId").GetGuid()));
        Assert.True(entries[1].GetProperty("person").GetProperty("administrator").GetBoolean());
        var raw = history.Body.GetRawText();
        Assert.DoesNotContain(Reason, raw, StringComparison.Ordinal);
        Assert.DoesNotContain(subject, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(niaAddress, raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Ops:", raw, StringComparison.Ordinal);

        // No log line holds the reason or the invited address.
        Assert.DoesNotContain(_api.Logs.Entries, e => e.AllText.Contains(Reason, StringComparison.Ordinal)
                                                       || e.AllText.Contains(niaAddress, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------- Closed, unknown, who may call

    [Fact]
    public async Task A_closed_dealer_refuses_every_staff_people_write_and_the_staff_resend_and_nothing_changes()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d.TenantId, sam.UserId);
        var (ivy, ivyAddress) = await InvitedAsync(d, "Ivy Invited", administrator: true);
        var op = await OperatorAsync();
        await CloseAsync(op, d.TenantId);
        var before = await StateAsync(d, sam.UserId, accountId);
        var emails = _api.Emails.Sent.Count;

        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId), "tenant-closed");
        await ExpectAsync(HttpStatusCode.Conflict, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("nia"))), "tenant-closed");
        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, sam.UserId), "tenant-closed");
        await ExpectAsync(HttpStatusCode.Conflict, StaffResendAsync(op.Client, d.TenantId, ivy), "tenant-closed");
        // Even an existing administrator, an unknown person or an address in use: the dealer is closed first.
        await ExpectAsync(HttpStatusCode.Conflict, MakeAdministratorAsync(op.Client, d.TenantId, ada.UserId), "tenant-closed");
        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(op.Client, d.TenantId, Guid.NewGuid()), "tenant-closed");

        Assert.Equal(before, await StateAsync(d, sam.UserId, accountId));
        Assert.Equal(emails, _api.Emails.Sent.Count);
        Assert.Equal(0, EmailsTo(ivyAddress));
        Assert.Equal(["Ops:SetTenantStatus"], await ActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task An_unknown_dealer_is_not_found_by_any_write()
    {
        var op = await OperatorAsync();
        var nowhere = Guid.NewGuid();
        await ExpectAsync(HttpStatusCode.NotFound, MakeAdministratorAsync(op.Client, nowhere, Guid.NewGuid()), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, InviteAdministratorAsync(op.Client, nowhere, InviteBody(NewAddress("nia"))), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(op.Client, nowhere, Guid.NewGuid()), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, StaffResendAsync(op.Client, nowhere, Guid.NewGuid()), "not-found");
        Assert.Empty(_api.Emails.Sent);
    }

    [Fact]
    public async Task The_list_and_every_write_are_refused_for_a_dealership_administrator_and_with_the_impersonation_header()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d.TenantId, sam.UserId);
        var (ivy, ivyAddress) = await InvitedAsync(d, "Ivy Invited", administrator: true);
        var op = await OperatorAsync();
        var before = await StateAsync(d, sam.UserId, accountId);

        foreach (var (client, impersonate) in new (HttpClient, Guid?)[] { (ada.Client, null), (op.Client, d.TenantId), (op.Client, Guid.NewGuid()) })
        {
            // Final fix S11: the staff re-send is refused with the impersonation header too (403 forbidden, as every operator tenant route).
            await ExpectAsync(HttpStatusCode.Forbidden, StaffResendAsync(client, d.TenantId, ivy, impersonate), "forbidden");
            await ExpectAsync(HttpStatusCode.Forbidden, ListAsync(client, d.TenantId, impersonate), "forbidden");
            await ExpectAsync(HttpStatusCode.Forbidden, MakeAdministratorAsync(client, d.TenantId, sam.UserId, impersonate: impersonate), "forbidden");
            await ExpectAsync(HttpStatusCode.Forbidden, InviteAdministratorAsync(client, d.TenantId, InviteBody(NewAddress("nia")), impersonate), "forbidden");
            await ExpectAsync(HttpStatusCode.Forbidden, ResetAsync(client, d.TenantId, sam.UserId, impersonate: impersonate), "forbidden");
        }

        Assert.Equal(before, await StateAsync(d, sam.UserId, accountId));
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Empty(_api.Emails.Sent);
        Assert.Equal(0, EmailsTo(ivyAddress));
    }

    [Fact]
    public async Task A_suspended_dealer_is_listed_and_takes_every_staff_people_write_only_closed_is_refused()
    {
        // Final fix S12: Suspended is not Closed.
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var (ivy, ivyAddress) = await InvitedAsync(d, "Ivy Invited", administrator: true);
        var op = await OperatorAsync();
        await ExpectAsync(HttpStatusCode.NoContent,
            SendAsync(op.Client, HttpMethod.Post, $"/ops/tenants/{d.TenantId}/status", new { status = "Suspended", reason = "Payment overdue" }));

        Assert.Equal(4, (await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId))).Body.GetArrayLength());
        Assert.Equal((true, false), await MadeAsync(MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId)));
        var nia = (await ExpectAsync(HttpStatusCode.Created, InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(NewAddress("nia")))))
            .Body.GetProperty("userId").GetGuid();
        Assert.True(await NoticeSentAsync(ResetAsync(op.Client, d.TenantId, pat.UserId)));
        await ExpectAsync(HttpStatusCode.NoContent, StaffResendAsync(op.Client, d.TenantId, ivy));

        Assert.Equal(5, (await ExpectAsync(HttpStatusCode.OK, ListAsync(op.Client, d.TenantId))).Body.GetArrayLength());
        Assert.Equal(["Ops:SetTenantStatus", "People:MadeAdministrator", "Ops:MakeAdministrator", "People:Invited", "Ops:InviteAdministrator",
            "People:TwoFactorReset", "Ops:ResetTwoFactor", "Ops:ResendInvite"], await ActionsAsync(d.TenantId));
        Assert.Equal(UserStatus.Invited, (await UserAsync(d.TenantId, nia))!.Status);
        Assert.Equal(1, EmailsTo(ivyAddress));
    }

    [Fact]
    public async Task A_body_the_server_cannot_read_answers_400_validation_failed_on_staff_and_dealer_writes_echoes_nothing_and_changes_nothing()
    {
        // Final fix S2: a missing, null, wrongly shaped, wrongly typed or cut-off JSON body was a 500 (BadHttpRequestException).
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d.TenantId, sam.UserId);
        var op = await OperatorAsync();
        var before = await StateAsync(d, sam.UserId, accountId);
        var people = await UserCountAsync(d.TenantId);

        var post = HttpMethod.Post;
        var writes = new (HttpClient Client, HttpMethod Method, string Path, string WrongType, Guid? Impersonate)[]
        {
            (op.Client, post, $"/ops/tenants/{d.TenantId}/people/{sam.UserId}/administrator", "{\"reason\":5}", null),
            (op.Client, post, $"/ops/tenants/{d.TenantId}/people/{sam.UserId}/two-factor-reset", "{\"reason\":[\"Ticket 4521\"]}", null),
            (ada.Client, post, "/api/admin/people", "{\"email\":5,\"displayName\":\"Sal Seller\"}", null),
            (ada.Client, HttpMethod.Put, $"/api/admin/people/{sam.UserId}", "{\"displayName\":{\"first\":\"Sam\"}}", null),
        };
        foreach (var (client, method, path, wrongType, impersonate) in writes)
        {
            foreach (var json in new[] { "", "null", "[]", wrongType, "{\"reason\":\"Ticket 45" })
            {
                var answer = await RawSendAsync(client, method, path, json, impersonate);
                var what = $"{path} {json}";
                Assert.True(answer.Status == HttpStatusCode.BadRequest, $"{what}: expected 400, got {(int)answer.Status}: {answer.Body}");
                Assert.Equal(Errors + "validation-failed", answer.Type);
                Assert.Equal(DealerPlatform.Api.Hosting.BadRequestExceptionHandler.Detail, answer.Body.GetProperty("detail").GetString());
                Assert.Empty(answer.ErrorFields);
                var text = answer.Body.GetRawText();
                // Only text that cannot occur in the body's own random ids (lowercase hex): "4521" alone could, "Ticket" (always
                // before it) cannot.
                var echoes = new[] { "Failed", "ReasonRequest", "PersonRequest", "Json", "System.", "LineNumber", "Ticket", "first", "Sal Seller" };
                foreach (var echo in echoes)
                    Assert.False(text.Contains(echo, StringComparison.Ordinal), $"{what}: the answer echoes {echo}: {text}");
            }
        }
        // Under view-as (no impersonation session) the dealer write is refused before its body is read, whatever the body.
        foreach (var json in new[] { "", "null", "[]", "{\"email\":5}", "{\"reason\":\"Ticket 45" })
            await ExpectAsync(HttpStatusCode.Forbidden, RawSendAsync(op.Client, post, "/api/admin/people", json, d.TenantId), "forbidden");

        // No content at all is the same 400. A body that is not JSON is the framework's 415, which is answered without an exception (the
        // generic status problem, unchanged by this fix) and echoes nothing either.
        var bare = await RawSendAsync(op.Client, post, $"/ops/tenants/{d.TenantId}/people/{sam.UserId}/administrator", null);
        Assert.True((HttpStatusCode.BadRequest, Errors + "validation-failed") == (bare.Status, bare.Type), $"{(int)bare.Status}: {bare.Body}");
        using var request = new HttpRequestMessage(post, $"/ops/tenants/{d.TenantId}/people/{sam.UserId}/administrator")
        {
            Content = new StringContent("reason=Ticket 4521", System.Text.Encoding.UTF8, "text/plain"),
        };
        using var plain = await op.Client.SendAsync(request);
        var plainText = await plain.Content.ReadAsStringAsync();
        Assert.True(HttpStatusCode.UnsupportedMediaType == plain.StatusCode, $"{(int)plain.StatusCode}: {plainText}");
        Assert.DoesNotContain("Ticket", plainText, StringComparison.Ordinal);

        Assert.Equal(before, await StateAsync(d, sam.UserId, accountId));
        Assert.Equal(people, await UserCountAsync(d.TenantId));
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Empty(_api.Emails.Sent);
        Assert.DoesNotContain(_api.Logs.Entries, e => e.Level >= LogLevel.Error);
    }

    // ---------------------------------------------------------------- concurrency under the People lock

    [Fact]
    public async Task Staff_making_an_administrator_and_the_dealer_deactivating_them_run_one_at_a_time_whichever_comes_first()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var op = await OperatorAsync();

        // The dealer's deactivation queued first: staff then find Sam deactivated.
        Task<Answer> deactivate, make;
        await using (await HoldPeopleLockAsync(d.TenantId))
        {
            deactivate = SendAsync(ada.Client, HttpMethod.Post, $"/api/admin/people/{sam.UserId}/deactivate");
            await WaitForApplockWaitersAsync(1);
            make = MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId);
            await WaitForApplockWaitersAsync(2);
            Assert.False(deactivate.IsCompleted || make.IsCompleted);
        }
        await ExpectAsync(HttpStatusCode.NoContent, deactivate);
        await ExpectAsync(HttpStatusCode.Conflict, make, "person-not-active");
        Assert.Equal(Expected((d.Main, d.Roles["Salesperson"])), await AssignmentsAsync(d.TenantId, sam.UserId));
        Assert.Equal(0, NoticesTo(sam.Email));

        // Staff queued first: Pat is made an administrator, then deactivated by the dealer.
        await using (await HoldPeopleLockAsync(d.TenantId))
        {
            make = MakeAdministratorAsync(op.Client, d.TenantId, pat.UserId);
            await WaitForApplockWaitersAsync(1);
            deactivate = SendAsync(ada.Client, HttpMethod.Post, $"/api/admin/people/{pat.UserId}/deactivate");
            await WaitForApplockWaitersAsync(2);
        }
        Assert.Equal((true, false), await MadeAsync(make));
        await ExpectAsync(HttpStatusCode.NoContent, deactivate);
        Assert.Equal(UserStatus.Disabled, (await UserAsync(d.TenantId, pat.UserId))!.Status);
        Assert.Equal(["People:Deactivated", "People:MadeAdministrator", "Ops:MakeAdministrator", "People:Deactivated"], await ActionsAsync(d.TenantId));
    }

    [Fact]
    public async Task Two_staff_calls_making_the_same_person_an_administrator_at_once_change_and_tell_them_once()
    {
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var op = await OperatorAsync();
        var second = await OperatorAsync();

        Task<Answer> first, again;
        await using (await HoldPeopleLockAsync(d.TenantId))
        {
            first = MakeAdministratorAsync(op.Client, d.TenantId, sam.UserId);
            again = MakeAdministratorAsync(second.Client, d.TenantId, sam.UserId);
            await WaitForApplockWaitersAsync(2);
        }
        var answers = new[] { await MadeAsync(first), await MadeAsync(again) };

        // Exactly one made the change (and told Sam); the other found Sam already an administrator.
        Assert.Equal([(false, true), (true, false)], answers.Order());
        Assert.Equal(Expected((d.Main, d.Roles["Salesperson"]), (d.Main, d.Roles["GroupAdmin"]), (d.Annex, d.Roles["GroupAdmin"])),
            await AssignmentsAsync(d.TenantId, sam.UserId));
        Assert.Equal(["People:MadeAdministrator", "Ops:MakeAdministrator"], await ActionsAsync(d.TenantId));
        Assert.Equal(1, NoticesTo(sam.Email));
    }

    [Fact]
    public async Task The_dealer_and_staff_inviting_the_same_address_at_once_make_one_person_and_one_in_use_answer()
    {
        var d = await DealershipAsync();
        var ada = await AdministratorAsync(d);
        var op = await OperatorAsync();

        foreach (var dealerFirst in new[] { true, false })
        {
            var address = NewAddress(dealerFirst ? "dee" : "sta");
            Task<Answer> dealer, staff;
            await using (await HoldPeopleLockAsync(d.TenantId))
            {
                if (dealerFirst)
                {
                    dealer = DealerInviteAsync(ada.Client, d, address);
                    await WaitForApplockWaitersAsync(1);
                    staff = InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(" " + address.ToUpperInvariant()));
                }
                else
                {
                    staff = InviteAdministratorAsync(op.Client, d.TenantId, InviteBody(address));
                    await WaitForApplockWaitersAsync(1);
                    dealer = DealerInviteAsync(ada.Client, d, address.ToUpperInvariant());
                }
                await WaitForApplockWaitersAsync(2);
            }
            var (winner, loser) = dealerFirst ? (dealer, staff) : (staff, dealer);
            var created = await ExpectAsync(HttpStatusCode.Created, winner);
            var id = dealerFirst ? created.Body.GetProperty("person").GetProperty("id").GetGuid() : created.Body.GetProperty("userId").GetGuid();
            var refused = (await ExpectAsync(HttpStatusCode.Conflict, loser, "person-address-in-use")).Body;
            // The dealer's refusal names the person; the staff refusal names nobody (final fix S10).
            if (dealerFirst)
                Assert.False(refused.TryGetProperty("personId", out _), refused.GetRawText());
            else
                Assert.Equal(id, refused.GetProperty("personId").GetGuid());
            await using var db = TenantScope.Create(Sql, d.TenantId);
            Assert.Equal(1, (await TestPeople.Directory(Sql).AllAsync(db, default)).Count(p => string.Equals(p.Email, address, StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(1, EmailsTo(address));
        }
    }

    // ---------------------------------------------------------------- the staff re-send on the shared runner

    [Fact]
    public async Task A_staff_resend_racing_an_acceptance_is_retried_after_the_deadlock_and_answers_conflict()
    {
        var d = await DealershipAsync();
        var (ace, address) = await InvitedAsync(d, "Ace Example", administrator: true);
        var inviteId = Guid.Parse(await InviteIdAsync(d, ace));
        var op = await OperatorAsync();

        // A second connection takes the acceptance's locks in its order (usp_AcceptInviteLink): the invitation row first, then the person.
        // Its deadlock priority makes the staff re-send the victim, deterministically.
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

        // The re-send locks the person, then usp_CreateInvite waits for the invitation row the acceptance holds.
        var resend = StaffResendAsync(op.Client, d.TenantId, ace);
        await using (var watcher = await Db.OpenAsync(Sql.AdminConnectionString))
        {
            for (var i = 0; ; i++)
            {
                if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                    break;
                Assert.True(i < 600, "The staff re-send never waited for the acceptance.");
                await Task.Delay(50);
            }
        }
        // The acceptance now updates the person: a deadlock, which the re-send loses; it runs again after this commits.
        await ExecAsync("UPDATE platform.[User] SET IdentityProviderSubject = @s, Status = N'Active' WHERE TenantId = @t AND Id = @u",
            ("@s", Guid.NewGuid().ToString("D")), ("@t", d.TenantId), ("@u", ace));
        await tx.CommitAsync();

        await ExpectAsync(HttpStatusCode.Conflict, resend, "conflict");
        Assert.Equal(0, (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", ace)))!);
        Assert.Empty(await ActionsAsync(d.TenantId));
        Assert.Equal(0, EmailsTo(address));
    }

    private async Task<string> InviteIdAsync(Dealership d, Guid userId)
    {
        await TestSignIn.InviteAsync(Sql, d.TenantId, userId);
        return ((Guid)(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT Id FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", userId)))!).ToString("D");
    }
}
