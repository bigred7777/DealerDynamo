using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DealerPlatform.Api.Auth;
using DealerPlatform.Api.Endpoints.Admin;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// Account recovery Task 1 (spec R4 to R10): <c>POST /api/admin/people/{id}/two-factor-reset</c> [adminResetPersonTwoFactor]. What a reset does
/// to the account (pinned through the real enrolment endpoints and <see cref="UserManager{TUser}"/>), to a sign-in waiting for its code, to a
/// code check racing it and to open sessions; the guards, the hourly limit, the notice email, audit and History, view-as. Names and addresses
/// are made up.
/// </summary>
[Collection("platform")]
public sealed class AdminTwoFactorResetTests : IAsyncLifetime
{
    private const string Errors = "https://dealer-platform/errors/";
    private static readonly TimeSpan PastRevalidation = TimeSpan.FromSeconds(61);

    private readonly PlatformFixture _platform;
    private readonly SwitchableEmailSender _emails;
    private readonly RefusingAccountValidator _refusals = new();
    private readonly ApiFactory _api;

    public AdminTwoFactorResetTests(PlatformFixture platform)
    {
        _platform = platform;
        _api = new ApiFactory(platform)
        {
            ConfigureServices = services =>
            {
                services.AddSingleton<IAccountEmailSender>(_emails!);
                services.AddSingleton<IUserValidator<IdentityAccount>>(_refusals);
            },
        };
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

        /// <summary>What a failing send throws (default: the production sender's provider failure).</summary>
        public Func<Exception> Failure = () => new AccountEmailSendException("sendgrid-timeout");

        public readonly System.Collections.Concurrent.ConcurrentQueue<AccountEmail> Failed = new();

        public async Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            if (Fail)
            {
                Failed.Enqueue(email);
                throw Failure();
            }
            await inner.SendAsync(email, ct);
        }
    }

    /// <summary>
    /// Final fix S3: refuses every account update of the one account it names (as a store refuses a write when the account changed under the
    /// request), and accepts every other.
    /// </summary>
    private sealed class RefusingAccountValidator : IUserValidator<IdentityAccount>
    {
        public volatile string? AccountId;

        /// <summary>Refuse only the update that turns two-factor on (a code check's own update still goes through).</summary>
        public volatile bool OnlyEnabling;

        public Task<IdentityResult> ValidateAsync(UserManager<IdentityAccount> manager, IdentityAccount user) =>
            Task.FromResult(string.Equals(user.Id.ToString("D"), AccountId, StringComparison.OrdinalIgnoreCase) && (!OnlyEnabling || user.TwoFactorEnabled)
                ? IdentityResult.Failed(new IdentityError { Code = "TestRefused", Description = "Refused by the test." })
                : IdentityResult.Success);
    }

    private sealed record Dealership(Guid TenantId, Guid Main, IReadOnlyDictionary<string, Guid> Roles);

    private async Task<Dealership> DealershipAsync()
    {
        var (tenantId, main) = await TestData.SeedTenantAsync(Sql, "Reset " + Guid.NewGuid().ToString("N")[..10]);
        await using var db = TenantScope.Create(Sql, tenantId);
        await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_ProvisionTenantRoles");
        var roles = await db.Set<Role>().AsNoTracking().Where(r => r.TemplateCode != null).ToDictionaryAsync(r => r.TemplateCode!, r => r.Id);
        return new Dealership(tenantId, main, roles);
    }

    private async Task<SignedInUser> PersonAsync(Dealership d, string name, string template = "Salesperson")
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, displayName: name);
        await using var db = TenantScope.Create(Sql, d.TenantId);
        db.Add(new UserRooftopRole { TenantId = d.TenantId, UserId = user.UserId, RooftopId = d.Main, RoleId = d.Roles[template] });
        await db.SaveChangesAsync();
        return user;
    }

    private Task<SignedInUser> AdministratorAsync(Dealership d, string name = "Ada Admin") => PersonAsync(d, name, "GroupAdmin");

    private sealed record Answer(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Response)
    {
        public string? Type => Body.ValueKind == JsonValueKind.Object && Body.TryGetProperty("type", out var t) ? t.GetString() : null;
    }

    private static async Task<Answer> SendAsync(HttpClient client, HttpMethod method, string path, Guid? impersonate = null, string? session = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
            request.Content = JsonContent.Create(new { });
        if (impersonate is { } t)
            request.Headers.Add("X-Impersonate-Tenant", t.ToString());
        if (session is not null)
            request.Headers.Add("X-Impersonation-Session", session);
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

    private static Task<Answer> ResetAsync(HttpClient client, Guid id, Guid? impersonate = null, string? session = null) =>
        SendAsync(client, HttpMethod.Post, $"/api/admin/people/{id}/two-factor-reset", impersonate, session);

    private static async Task<bool> NoticeSentAsync(Task<Answer> call) =>
        (await ExpectAsync(HttpStatusCode.OK, call)).Body.GetProperty("noticeSent").GetBoolean();

    private async Task<Guid> AccountIdAsync(Dealership d, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, d.TenantId);
        return Guid.Parse((await db.Set<User>().AsNoTracking().SingleAsync(u => u.Id == userId)).IdentityProviderSubject!);
    }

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

    private async Task<List<(string Action, Guid EntityId, Guid? UserId, string? Before, string? After)>> AuditAsync(Guid tenantId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return [.. (await db.Set<AuditLog>().AsNoTracking().Where(a => a.Action.StartsWith("People:")).OrderBy(a => a.At).ThenBy(a => a.CreatedAt)
            .Select(a => new { a.Action, a.EntityId, a.UserId, a.BeforeJson, a.AfterJson }).ToListAsync())
            .Select(a => (a.Action, a.EntityId, a.UserId, a.BeforeJson, a.AfterJson))];
    }

    private int NoticesTo(string address) =>
        _api.Emails.Sent.Count(e => e.Kind == AccountEmailKind.SecurityNotice && string.Equals(e.To, address, StringComparison.OrdinalIgnoreCase));

    private async Task<T> WithUsersAsync<T>(Func<UserManager<IdentityAccount>, Task<T>> work)
    {
        await using var scope = _api.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>());
    }

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string path, object body) => client.PostAsJsonAsync(path, body);

    // ---------------------------------------------------------------- what a reset does

    [Fact]
    public async Task A_reset_removes_the_authenticator_and_every_recovery_code_turns_two_factor_off_and_changes_the_stamp_but_not_the_password()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var before = await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            Assert.True(account.TwoFactorEnabled);
            Assert.Equal(sam.AuthenticatorKey, await users.GetAuthenticatorKeyAsync(account));
            Assert.Equal(10, await users.CountRecoveryCodesAsync(account));
            return (account.SecurityStamp, account.PasswordHash);
        });

        Assert.True(await NoticeSentAsync(ResetAsync(admin.Client, sam.UserId)));

        await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            Assert.False(account.TwoFactorEnabled);
            Assert.Null(await users.GetAuthenticatorKeyAsync(account));
            Assert.Equal(0, await users.CountRecoveryCodesAsync(account));
            Assert.NotEqual(before.SecurityStamp, account.SecurityStamp);
            Assert.Equal(before.PasswordHash, account.PasswordHash);
            Assert.True(await users.CheckPasswordAsync(account, sam.Password));
            // The old authenticator and every old recovery code are refused by Identity itself.
            Assert.False(await users.VerifyTwoFactorTokenAsync(account, users.Options.Tokens.AuthenticatorTokenProvider,
                Totp.Code(sam.AuthenticatorKey, _api.Time.GetUtcNow().AddSeconds(90))));
            foreach (var code in sam.RecoveryCodes)
                Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(account, code)).Succeeded);
            return 0;
        });

        // The next password sign-in is taken through enrolment, with a new key and ten new codes, as a new person is.
        var client = _api.NewClient();
        var login = await TestSignIn.LoginAsync(client, sam.Email, sam.Password);
        Assert.Equal((false, true), (login.RequiresTwoFactor, login.MfaEnrollmentRequired));
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        Assert.NotEqual(sam.AuthenticatorKey, key);
        _api.Time.Advance(PastRevalidation);
        var codes = await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()));
        Assert.Equal(10, codes.Count);
        Assert.Empty(codes.Intersect(sam.RecoveryCodes));
        await TestSignIn.RefreshAntiforgeryAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_sign_in_waiting_for_its_code_cannot_finish_with_the_old_authenticator_or_an_old_recovery_code()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        _api.Time.Advance(PastRevalidation); // past every time step the set-up spent

        // Password accepted, code step pending: then the reset.
        var waiting = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(waiting, sam.Email, sam.Password)).RequiresTwoFactor);
        var recoveryWaiting = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(recoveryWaiting, sam.Email, sam.Password)).RequiresTwoFactor);
        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, sam.UserId));

        var totp = await PostAsync(waiting, "/api/account/login/2fa", new { code = Totp.Code(sam.AuthenticatorKey, _api.Time.GetUtcNow()), rememberMachine = false });
        Assert.Equal(HttpStatusCode.Unauthorized, totp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await waiting.GetAsync("/api/me")).StatusCode);
        var recovery = await PostAsync(recoveryWaiting, "/api/account/login/recovery", new { code = sam.RecoveryCodes[0] });
        Assert.Equal(HttpStatusCode.Unauthorized, recovery.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await recoveryWaiting.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task A_code_check_or_recovery_code_redeem_that_read_the_account_before_the_reset_cannot_save_after_it()
    {
        // The race: a sign-in read the account (old key, old codes) just before the reset committed, and checks the code just after.
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        _api.Time.Advance(PastRevalidation);
        var code = Totp.Code(sam.AuthenticatorKey, _api.Time.GetUtcNow());

        await using var totpScope = _api.Services.CreateAsyncScope();
        var totpUsers = totpScope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var staleForTotp = (await totpUsers.FindByIdAsync(accountId.ToString()))!;
        Assert.Equal(sam.AuthenticatorKey, await totpUsers.GetAuthenticatorKeyAsync(staleForTotp)); // the key row is now in its change tracker

        await using var recoveryScope = _api.Services.CreateAsyncScope();
        var recoveryUsers = recoveryScope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var staleForRecovery = (await recoveryUsers.FindByIdAsync(accountId.ToString()))!;
        Assert.Equal(10, await recoveryUsers.CountRecoveryCodesAsync(staleForRecovery));

        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, sam.UserId));

        // Both still hold the old key and codes in memory; neither can save its step, so neither can complete a sign-in.
        Assert.False(await totpUsers.VerifyTwoFactorTokenAsync(staleForTotp, totpUsers.Options.Tokens.AuthenticatorTokenProvider, code));
        Assert.False((await recoveryUsers.RedeemTwoFactorRecoveryCodeAsync(staleForRecovery, sam.RecoveryCodes[1])).Succeeded);

        await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            Assert.False(account.TwoFactorEnabled);
            Assert.Null(await users.GetAuthenticatorKeyAsync(account));
            Assert.Equal(0, await users.CountRecoveryCodesAsync(account));
            return 0;
        });
    }

    [Fact]
    public async Task An_open_session_is_refused_after_the_stamp_revalidation_and_the_password_still_works()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/me")).StatusCode);

        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, sam.UserId));
        _api.Time.Advance(PastRevalidation);

        Assert.Equal(HttpStatusCode.Unauthorized, (await sam.Client.GetAsync("/api/me")).StatusCode);
        // The administrator's own session is untouched.
        Assert.Equal(HttpStatusCode.OK, (await admin.Client.GetAsync("/api/me")).StatusCode);
        var login = await TestSignIn.LoginAsync(_api.NewClient(), sam.Email, sam.Password);
        Assert.True(login.MfaEnrollmentRequired);
    }

    [Fact]
    public async Task Resetting_twice_is_harmless_and_a_deactivated_person_who_joined_may_be_reset()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        Assert.True(await NoticeSentAsync(ResetAsync(admin.Client, sam.UserId)));
        Assert.True(await NoticeSentAsync(ResetAsync(admin.Client, sam.UserId)));
        Assert.Equal(2, NoticesTo(sam.Email));
        Assert.True((await TestSignIn.LoginAsync(_api.NewClient(), sam.Email, sam.Password)).MfaEnrollmentRequired);

        var joe = await PersonAsync(d, "Joe Gone");
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(admin.Client, HttpMethod.Post, $"/api/admin/people/{joe.UserId}/deactivate"));
        Assert.True(await NoticeSentAsync(ResetAsync(admin.Client, joe.UserId)));
        Assert.Equal(["People:TwoFactorReset", "People:TwoFactorReset", "People:Deactivated", "People:TwoFactorReset"],
            (await AuditAsync(d.TenantId)).Select(a => a.Action));
    }

    // ---------------------------------------------------------------- guards

    [Fact]
    public async Task People_who_have_not_joined_yourself_and_unknown_or_other_dealerships_ids_are_refused_and_nothing_changes()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var (invited, invitedAddress) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Ivy Invited");
        var (withdrawn, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Wes Withdrawn");
        await ExpectAsync(HttpStatusCode.NoContent, SendAsync(admin.Client, HttpMethod.Post, $"/api/admin/people/{withdrawn}/deactivate"));
        var other = await DealershipAsync();
        var stranger = await PersonAsync(other, "Oda Elsewhere");
        var strangerAccount = await AccountIdAsync(other, stranger.UserId);
        var strangerBefore = await AccountStateAsync(strangerAccount);
        var adminAccount = await AccountIdAsync(d, admin.UserId);
        var adminBefore = await AccountStateAsync(adminAccount);

        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, invited), "person-not-joined");
        await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, withdrawn), "person-not-joined");
        var yourself = await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, admin.UserId), "cannot-change-yourself");
        // Final fix S13: the same words as the web app's.
        Assert.Equal("You cannot reset your own two-factor. Another administrator or DealerDynamo support can do it.",
            yourself.Body.GetProperty("detail").GetString());
        await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(admin.Client, Guid.NewGuid()), "not-found");
        await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(admin.Client, stranger.UserId), "not-found");

        Assert.Equal(strangerBefore, await AccountStateAsync(strangerAccount));
        Assert.Equal(adminBefore, await AccountStateAsync(adminAccount));
        Assert.Equal(HttpStatusCode.OK, (await stranger.Client.GetAsync("/api/me")).StatusCode);
        Assert.Equal(["People:InvitationWithdrawn"], (await AuditAsync(d.TenantId)).Select(a => a.Action));
        Assert.Empty(await AuditAsync(other.TenantId));
        Assert.Equal(0, NoticesTo(invitedAddress));
        Assert.Equal(0, NoticesTo(stranger.Email));
        Assert.Equal(0, NoticesTo(admin.Email));
    }

    [Fact]
    public async Task A_broken_account_link_or_an_operators_account_is_refused_as_not_joined_logged_with_ids_only_and_nothing_changes()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var before = await AccountStateAsync(accountId);

        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 1 WHERE Id = @a", ("@a", accountId));
        try
        {
            var refused = await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, sam.UserId), "person-not-joined");
            Assert.DoesNotContain(accountId.ToString(), refused.Body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 0 WHERE Id = @a", ("@a", accountId));
        }

        Assert.Equal(before, await AccountStateAsync(accountId));
        Assert.Empty(await AuditAsync(d.TenantId));
        Assert.Equal(0, NoticesTo(sam.Email));
        var logged = Assert.Single(_api.Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("Two-factor reset", StringComparison.Ordinal));
        Assert.Contains(sam.UserId.ToString(), logged.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(accountId.ToString(), logged.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(sam.Email, logged.AllText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_non_administrator_and_an_administrator_demoted_or_deactivated_behind_warm_caches_are_refused_and_nothing_changes()
    {
        var d = await DealershipAsync();
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var before = await AccountStateAsync(accountId);
        var salesperson = await PersonAsync(d, "Pat Sales");
        await ExpectAsync(HttpStatusCode.Forbidden, ResetAsync(salesperson.Client, sam.UserId));

        foreach (var how in new[] { "demoted", "deactivated" })
        {
            var stale = await AdministratorAsync(d, "Stan Stale " + how);
            await AdministratorAsync(d, "Kay Keeper " + how);
            // Warm the caller's cached permissions and status, then change them in the database only.
            await ExpectAsync(HttpStatusCode.OK, SendAsync(stale.Client, HttpMethod.Get, "/api/admin/people"));
            if (how == "demoted")
            {
                await using var db = TenantScope.Create(Sql, d.TenantId);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE platform.UserRooftopRole WHERE TenantId = {d.TenantId} AND UserId = {stale.UserId} AND RoleId = {d.Roles["GroupAdmin"]}");
            }
            else
                await ChatTestUsers.SetStatusAsync(Sql, d.TenantId, stale.UserId, UserStatus.Disabled);
            await ExpectAsync(HttpStatusCode.Forbidden, ResetAsync(stale.Client, sam.UserId), "forbidden");
        }

        Assert.Equal(before, await AccountStateAsync(accountId));
        Assert.Empty(await AuditAsync(d.TenantId));
        Assert.Equal(0, NoticesTo(sam.Email));
    }

    [Fact]
    public async Task Staff_viewing_as_the_dealer_cannot_reset_with_or_without_a_session()
    {
        var d = await DealershipAsync();
        await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var before = await AccountStateAsync(accountId);
        var op = await OperatorSignIn.CreateAsync(_api.Services, _api.NewClient, _api.Time);
        var session = (await ImpersonationTestSessions.StartSessionAsync(op, d.TenantId)).SessionId.ToString("D");

        foreach (var withSession in new[] { session, null })
            await ExpectAsync(HttpStatusCode.Forbidden, ResetAsync(op.Client, sam.UserId, d.TenantId, withSession), "forbidden");

        Assert.Equal(before, await AccountStateAsync(accountId));
        Assert.Empty(await AuditAsync(d.TenantId));
        Assert.Equal(0, NoticesTo(sam.Email));
    }

    [Fact]
    public async Task The_handler_refuses_an_impersonating_request_before_reading_anything()
    {
        var request = new RequestTenantContext();
        request.SetImpersonation(Guid.NewGuid(), "operator-subject", Guid.NewGuid(), "Checking the dealer's people");

        // Null services: a handler that touched any of them would throw instead of answering.
        var problem = Assert.IsType<ProblemHttpResult>(
            await AdminEndpoints.ResetPersonTwoFactorAsync(Guid.NewGuid(), new DefaultHttpContext(), request, null!, null!, null!, null!, default));
        Assert.Equal((403, Errors + "forbidden"), (problem.StatusCode, problem.ProblemDetails.Type));
    }

    [Fact]
    public async Task A_reset_waits_for_the_dealerships_People_lock()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var before = await AccountStateAsync(accountId);

        Task<Answer> reset;
        await using (var connection = new SqlConnection(Sql.AppConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText = "EXEC sys.sp_getapplock @Resource = @r, @LockMode = N'Exclusive', @LockOwner = N'Transaction';";
                command.Parameters.AddWithValue("@r", AdminEndpoints.PeopleLockResource(d.TenantId));
                await command.ExecuteNonQueryAsync();
            }
            reset = ResetAsync(admin.Client, sam.UserId);
            await WaitForApplockWaiterAsync();
            Assert.False(reset.IsCompleted);
            Assert.Equal(before, await AccountStateAsync(accountId));
        }
        await ExpectAsync(HttpStatusCode.OK, reset);
        Assert.NotEqual(before, await AccountStateAsync(accountId));
    }

    private async Task WaitForApplockWaiterAsync()
    {
        await using var admin = await Db.OpenAsync(Sql.AdminConnectionString);
        for (var i = 0; i < 600; i++)
        {
            var waiting = (int)(await Db.ScalarAsync(admin,
                "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE resource_type = N'APPLICATION' AND request_status = N'WAIT' AND resource_database_id = DB_ID()"))!;
            if (waiting >= 1)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("No request waited for the People lock.");
    }

    // ---------------------------------------------------------------- limit

    [Fact]
    public async Task At_most_ten_resets_an_hour_per_dealership_counted_after_every_refusal()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var bea = await AdministratorAsync(d, "Bea Admin");
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        var (invited, _) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Ivy Invited");

        for (var i = 0; i < 10; i++)
        {
            // Refusals answered before the limit is counted: they never use it up.
            await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, invited), "person-not-joined");
            await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, admin.UserId), "cannot-change-yourself");
            await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(admin.Client, Guid.NewGuid()), "not-found");
            await ExpectAsync(HttpStatusCode.OK, ResetAsync(i % 2 == 0 ? admin.Client : bea.Client, sam.UserId));
        }

        var patAccount = await AccountIdAsync(d, pat.UserId);
        var patBefore = await AccountStateAsync(patAccount);
        var refused = await ExpectAsync(HttpStatusCode.TooManyRequests, ResetAsync(bea.Client, pat.UserId), "rate-limited");
        Assert.True(int.Parse(refused.Response.Headers.GetValues("Retry-After").Single(), System.Globalization.CultureInfo.InvariantCulture) is > 0 and <= 3600);
        Assert.Equal(patBefore, await AccountStateAsync(patAccount));
        Assert.Equal(0, NoticesTo(pat.Email));
        Assert.Equal(10, (await AuditAsync(d.TenantId)).Count(a => a.Action == "People:TwoFactorReset"));

        // Another dealership has its own.
        var other = await DealershipAsync();
        await ExpectAsync(HttpStatusCode.OK, ResetAsync((await AdministratorAsync(other)).Client, (await PersonAsync(other, "Oli Other")).UserId));
    }

    // ---------------------------------------------------------------- notice, audit, History, secrets

    [Fact]
    public async Task The_person_is_told_by_a_notice_with_no_link_and_a_failed_notice_leaves_the_reset_standing()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        Assert.True(await NoticeSentAsync(ResetAsync(admin.Client, sam.UserId)));
        var notice = Assert.Single(_api.Emails.Sent, e => e.Kind == AccountEmailKind.SecurityNotice);
        Assert.Equal((sam.Email, SecurityNoticeKind.TwoFactorReset, (string?)null), (notice.To, notice.Notice!.Value, notice.Link));

        var pat = await PersonAsync(d, "Pat Sales");
        var accountId = await AccountIdAsync(d, pat.UserId);
        _emails.Fail = true;
        try
        {
            Assert.False(await NoticeSentAsync(ResetAsync(admin.Client, pat.UserId)));
        }
        finally
        {
            _emails.Fail = false;
        }
        Assert.Single(_emails.Failed);
        Assert.Equal(0, NoticesTo(pat.Email)); // not retried behind the caller's back
        await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            Assert.False(account.TwoFactorEnabled);
            Assert.Null(await users.GetAuthenticatorKeyAsync(account));
            return 0;
        });
        Assert.Equal(2, (await AuditAsync(d.TenantId)).Count(a => a.Action == "People:TwoFactorReset"));
        var logged = Assert.Single(_api.Logs.Entries, e => e.Category == typeof(SecurityNotices).FullName && e.Level == LogLevel.Error);
        Assert.Contains(pat.UserId.ToString(), logged.AllText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(nameof(AccountEmailSendException), logged.AllText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task One_audit_row_and_one_History_entry_by_the_administrators_name_and_no_key_code_or_address_anywhere()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d, "Ada Admin");
        var local = "quill.reset" + Guid.NewGuid().ToString("N")[..8];
        var quill = await TestSignIn.CreateAsync(Sql, _api.NewClient, d.TenantId, _api.Time, email: local + "@example.com", displayName: "Quill Reset");
        var problems = new List<string>();
        _emails.Fail = true;
        try
        {
            await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, quill.UserId));
        }
        finally
        {
            _emails.Fail = false;
        }
        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, quill.UserId));
        problems.Add((await ExpectAsync(HttpStatusCode.Conflict, ResetAsync(admin.Client, admin.UserId))).Body.GetRawText());
        problems.Add((await ExpectAsync(HttpStatusCode.NotFound, ResetAsync(admin.Client, Guid.NewGuid()))).Body.GetRawText());

        var audit = await AuditAsync(d.TenantId);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a => Assert.Equal(("People:TwoFactorReset", quill.UserId, (Guid?)admin.UserId, (string?)null, (string?)null),
            (a.Action, a.EntityId, a.UserId, a.Before, a.After)));

        var history = await ExpectAsync(HttpStatusCode.OK, SendAsync(admin.Client, HttpMethod.Get, "/api/admin/history?take=200"));
        var entries = history.Body.EnumerateArray().Where(e => e.GetProperty("action").GetString() == "People:TwoFactorReset").ToList();
        Assert.Equal(2, entries.Count);
        foreach (var entry in entries)
        {
            Assert.Equal(("Ada Admin", "Person", "User"),
                (entry.GetProperty("actor").GetString(), entry.GetProperty("what").GetString(), entry.GetProperty("entityType").GetString()));
            var person = entry.GetProperty("person");
            Assert.Equal((quill.UserId, "Quill Reset"), (person.GetProperty("personId").GetGuid(), person.GetProperty("personName").GetString()));
            Assert.Equal(JsonValueKind.Null, person.GetProperty("before").ValueKind);
            Assert.Equal(JsonValueKind.Null, person.GetProperty("after").ValueKind);
            Assert.Equal(JsonValueKind.Null, person.GetProperty("administrator").ValueKind);
        }

        await using var tenantConnection = await Db.OpenAsync(Sql.AdminConnectionString, d.TenantId);
        var auditRows = (await Db.QueryAsync(tenantConnection,
                "SELECT CONCAT(Action, N' ', BeforeJson, N' ', AfterJson) FROM platform.AuditLog WHERE TenantId = @t AND Action = N'People:TwoFactorReset'",
                ("@t", d.TenantId)))
            .Select(r => (string)r[0]!).ToList();
        var texts = problems.Append(history.Body.GetRawText()).Concat(auditRows).Concat(_api.Logs.Entries.Select(e => e.AllText)).ToList();
        var secrets = quill.RecoveryCodes.Append(quill.AuthenticatorKey).Append(local).ToList();
        for (var i = 0; i < texts.Count; i++)
            foreach (var secret in secrets)
                Assert.False(texts[i].Contains(secret, StringComparison.OrdinalIgnoreCase), $"Text {i} of {texts.Count} holds a key, a recovery code or the address.");
    }

    // ---------------------------------------------------------------- fix round 1: no stale session may enrol (C1)

    /// <summary>Whether <paramref name="response"/> clears the application cookie (an expired <c>__Host-dp</c>).</summary>
    private static bool ClearsSessionCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var cookies)
        && cookies.Any(c => c.StartsWith(AuthSetup.ApplicationCookieName + "=", StringComparison.Ordinal)
                            && c.Contains("expires=Thu, 01 Jan 1970", StringComparison.OrdinalIgnoreCase));

    private async Task<(bool TwoFactorEnabled, string? Key, string Stamp)> AccountNowAsync(Guid accountId) =>
        await WithUsersAsync(async users =>
        {
            var account = (await users.FindByIdAsync(accountId.ToString()))!;
            return (account.TwoFactorEnabled, await users.GetAuthenticatorKeyAsync(account), account.SecurityStamp!);
        });

    /// <summary>The person's own next password sign-in is taken through enrolment, end to end.</summary>
    private async Task EnrolsAfresh(SignedInUser person)
    {
        var client = _api.NewClient();
        var login = await TestSignIn.LoginAsync(client, person.Email, person.Password);
        Assert.Equal((false, true), (login.RequiresTwoFactor, login.MfaEnrollmentRequired));
        var key = await TestSignIn.GetAuthenticatorKeyAsync(client);
        Assert.NotEqual(person.AuthenticatorKey, key);
        _api.Time.Advance(PastRevalidation);
        Assert.Equal(10, (await TestSignIn.VerifyAuthenticatorAsync(client, Totp.Code(key, _api.Time.GetUtcNow()))).Count);
        await TestSignIn.RefreshAntiforgeryAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me")).StatusCode);
        // And the next sign-in asks for a code from the key the person chose.
        var again = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(again, person.Email, person.Password)).RequiresTwoFactor);
    }

    [Fact]
    public async Task A_full_session_opened_before_the_reset_cannot_enrol_an_authenticator_and_is_signed_out_at_once()
    {
        // The reviewer's takeover: a left-behind full session, within the 60 s before its stamp is revalidated (no clock advance here).
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var second = _api.NewClient(); // a second full session of Sam's, also opened before the reset
        _api.Time.Advance(PastRevalidation);
        await TestSignIn.SignInWithTotpAsync(second, sam.Email, sam.Password, sam.AuthenticatorKey, _api.Time.GetUtcNow());
        Assert.Equal(HttpStatusCode.OK, (await sam.Client.GetAsync("/api/me")).StatusCode);

        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, sam.UserId));
        var afterReset = await AccountNowAsync(accountId);
        Assert.Equal((false, (string?)null), (afterReset.TwoFactorEnabled, afterReset.Key));

        var key = await sam.Client.GetAsync("/api/account/authenticator");
        Assert.Equal(HttpStatusCode.Unauthorized, key.StatusCode);
        Assert.True(ClearsSessionCookie(key), "getAuthenticator did not clear the stale session's cookie.");
        Assert.DoesNotContain("sharedKey", await key.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var verify = await PostAsync(second, "/api/account/authenticator/verify", new { code = "123456" });
        Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
        Assert.True(ClearsSessionCookie(verify), "verifyAuthenticator did not clear the stale session's cookie.");

        // Final fix S4: the stamp did not match, so there was no account object: each warning still names the account (from the cookie).
        var stale = _api.Logs.Entries.Where(e => e.Message.StartsWith("Enrollment refused to a stale session", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, stale.Count);
        Assert.All(stale, e => Assert.Equal(accountId, e.Values.Single(v => v.Key == "AccountId").Value));

        // No key was created and nothing changed by those calls; both sessions are gone.
        Assert.Equal(afterReset, await AccountNowAsync(accountId));
        Assert.Equal(HttpStatusCode.Unauthorized, (await sam.Client.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.GetAsync("/api/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await sam.Client.GetAsync("/api/account/authenticator")).StatusCode);
        Assert.Equal(afterReset, await AccountNowAsync(accountId));

        await EnrolsAfresh(sam);
    }

    [Fact]
    public async Task An_enrolment_restricted_session_opened_before_the_reset_cannot_enrol_either()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        // Joined, never enrolled: two password sign-ins, each restricted to enrolment, both before the reset.
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Nia New");
        await TestSignIn.AcceptInviteAsync(_api.NewClient(), await TestSignIn.InviteAsync(Sql, d.TenantId, userId));
        var first = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(first, email, TestSignIn.Password)).MfaEnrollmentRequired);
        var second = _api.NewClient();
        Assert.True((await TestSignIn.LoginAsync(second, email, TestSignIn.Password)).MfaEnrollmentRequired);
        var accountId = await AccountIdAsync(d, userId);

        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, userId));
        var afterReset = await AccountNowAsync(accountId);
        Assert.Null(afterReset.Key);

        var key = await first.GetAsync("/api/account/authenticator");
        Assert.Equal(HttpStatusCode.Unauthorized, key.StatusCode);
        Assert.True(ClearsSessionCookie(key));
        var verify = await PostAsync(second, "/api/account/authenticator/verify", new { code = "123456" });
        Assert.Equal(HttpStatusCode.Unauthorized, verify.StatusCode);
        Assert.True(ClearsSessionCookie(verify));
        Assert.Equal(afterReset, await AccountNowAsync(accountId));

        await EnrolsAfresh(new SignedInUser(_api.NewClient(), d.TenantId, userId, email, TestSignIn.Password, "", []));
    }

    [Fact]
    public async Task An_enrolment_write_the_account_store_refuses_signs_the_session_out_and_shows_no_key_and_no_codes()
    {
        // Final fix S3: getAuthenticator's key creation and verifyAuthenticator's two-factor switch each check the store's answer.
        var d = await DealershipAsync();
        var (userId, email) = await TestSignIn.CreateInvitedUserAsync(Sql, d.TenantId, displayName: "Nia New");
        await TestSignIn.AcceptInviteAsync(_api.NewClient(), await TestSignIn.InviteAsync(Sql, d.TenantId, userId));
        var accountId = await AccountIdAsync(d, userId);
        try
        {
            var first = _api.NewClient();
            Assert.True((await TestSignIn.LoginAsync(first, email, TestSignIn.Password)).MfaEnrollmentRequired);
            var before = await AccountNowAsync(accountId);
            _refusals.AccountId = accountId.ToString("D");
            var key = await first.GetAsync("/api/account/authenticator");
            Assert.Equal(HttpStatusCode.Unauthorized, key.StatusCode);
            Assert.True(ClearsSessionCookie(key), "getAuthenticator did not clear the session's cookie after a refused write.");
            Assert.DoesNotContain("sharedKey", await key.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Equal(before, await AccountNowAsync(accountId));
            Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/me")).StatusCode);

            // The key is created; then the switch to two-factor is refused: no codes, two-factor stays off, the session is gone.
            _refusals.AccountId = null;
            var second = _api.NewClient();
            Assert.True((await TestSignIn.LoginAsync(second, email, TestSignIn.Password)).MfaEnrollmentRequired);
            var shared = await TestSignIn.GetAuthenticatorKeyAsync(second);
            var withKey = await AccountNowAsync(accountId);
            _refusals.OnlyEnabling = true;
            _refusals.AccountId = accountId.ToString("D");
            var verify = await PostAsync(second, "/api/account/authenticator/verify", new { code = Totp.Code(shared, _api.Time.GetUtcNow()) });
            Assert.True(HttpStatusCode.Unauthorized == verify.StatusCode, $"{(int)verify.StatusCode}: {await verify.Content.ReadAsStringAsync()}");
            Assert.True(ClearsSessionCookie(verify), "verifyAuthenticator did not clear the session's cookie after a refused write.");
            Assert.DoesNotContain("recoveryCodes", await verify.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var afterVerify = await AccountNowAsync(accountId);
            Assert.Equal((false, withKey.Key), (afterVerify.TwoFactorEnabled, afterVerify.Key));
            Assert.Equal(0, await WithUsersAsync(async users => await users.CountRecoveryCodesAsync((await users.FindByIdAsync(accountId.ToString()))!)));
            Assert.Equal(2, _api.Logs.Entries.Count(e => e.Level == LogLevel.Warning
                                                         && e.Message.StartsWith("Enrollment write refused for account " + accountId.ToString("D"), StringComparison.Ordinal)));
        }
        finally
        {
            _refusals.AccountId = null;
            _refusals.OnlyEnabling = false;
        }

        await EnrolsAfresh(new SignedInUser(_api.NewClient(), d.TenantId, userId, email, TestSignIn.Password, "", []));
    }

    [Fact]
    public async Task A_password_reset_link_sent_before_a_two_factor_reset_is_refused_after_it()
    {
        // Final fix S6 (the reviewer's probe, kept): the reset changes the security stamp, which the password-reset token is bound to.
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var accountId = await AccountIdAsync(d, sam.UserId);
        var anonymous = _api.NewClient();
        await TestSignIn.RefreshAntiforgeryAsync(anonymous);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(anonymous, "/api/account/password/forgot", new { email = sam.Email })).StatusCode);
        var token = QueryHelpers.ParseQuery(new Uri((await _api.Emails.WaitForAsync(AccountEmailKind.PasswordReset, sam.Email)).Link!).Query)["token"].ToString();

        await ExpectAsync(HttpStatusCode.OK, ResetAsync(admin.Client, sam.UserId));
        var afterReset = await AccountStateAsync(accountId);

        var refused = await PostAsync(anonymous, "/api/account/password/reset", new { email = sam.Email, token, newPassword = "Brand-New-Password-7" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal(Errors + "invalid-token", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("type").GetString());
        Assert.Equal(afterReset, await AccountStateAsync(accountId));
        // The old password still works (through enrolment).
        Assert.True((await TestSignIn.LoginAsync(_api.NewClient(), sam.Email, sam.Password)).MfaEnrollmentRequired);
    }

    [Fact]
    public async Task A_notice_whose_sender_is_cancelled_or_times_out_answers_not_sent_never_500()
    {
        var d = await DealershipAsync();
        var admin = await AdministratorAsync(d);
        var sam = await PersonAsync(d, "Sam Sales");
        var pat = await PersonAsync(d, "Pat Sales");
        _emails.Fail = true;
        try
        {
            _emails.Failure = () => new OperationCanceledException("The provider call was cancelled.");
            Assert.False(await NoticeSentAsync(ResetAsync(admin.Client, sam.UserId)));
            _emails.Failure = () => new TaskCanceledException("The provider call timed out.", new TimeoutException());
            Assert.False(await NoticeSentAsync(ResetAsync(admin.Client, pat.UserId)));
        }
        finally
        {
            _emails.Fail = false;
        }
        Assert.Equal(2, (await AuditAsync(d.TenantId)).Count(a => a.Action == "People:TwoFactorReset"));
    }
}
