using System.Buffers.Text;
using System.Security.Cryptography;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Migrator;
using DealerPlatform.Testing;
using DealerPlatform.Identity.PersonalData;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DealerPlatform.Platform.Tests.Identity;

[Collection("platform")]
public class IdentityTests(PlatformFixture platform)
{
    private const string Password = "Correct-Horse-9-Battery";

    private SqlServerFixture Sql => platform.Sql;

    private static readonly string[] IdentityTables =
        ["Account", "AccountClaim", "AccountLogin", "AccountToken", "DataProtectionKey", "Invite", "PersonalDataKey"];

    private static string NewEmail() => $"u{Guid.NewGuid():N}@example.test";

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "Id " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    /// <summary>A platform.User awaiting an invite, inserted as dp_app in its tenant, stored encrypted (<see cref="TestPeople"/>).</summary>
    private async Task<(Guid TenantId, Guid UserId, string Email)> InvitedUserAsync(Guid? tenantId = null, string? email = null)
    {
        var t = tenantId ?? await TenantAsync();
        email ??= NewEmail();
        var user = await TestPeople.NewAsync(Sql, t, email, "Invitee", UserStatus.Invited);
        await using var db = TenantScope.Create(Sql, t);
        db.Add(user);
        await db.SaveChangesAsync();
        return (t, user.Id, email);
    }

    private async Task<string> InviteAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.CreateInviteAsync(userId, default);
    }

    private static byte[] Hash(string token) => SHA256.HashData(Base64Url.DecodeFromChars(token));

    /// <summary>
    /// <c>platform.usp_AcceptInviteLinkV2</c> given the invitation's own fingerprint (the address matches), so a refusal is for another reason.
    /// Its predecessor refuses every call since people data encryption Task 7.
    /// </summary>
    private const string AcceptLinkWithTheInvitationsFingerprint =
        "DECLARE @f binary(32) = (SELECT EmailFingerprint FROM [identity].Invite WHERE Id = @i); "
        + "EXEC platform.usp_AcceptInviteLinkV2 @InviteId = @i, @AccountId = @a, @EmailFingerprint = @f;";

    private async Task<Guid> InviteIdAsync(string token) =>
        (Guid)(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT Id FROM [identity].Invite WHERE TokenHash = @h", ("@h", Hash(token))))!;

    private async Task<(string Status, string? Subject)> UserStateAsync(Guid tenantId, Guid userId)
    {
        // RLS applies to the admin login too, so read inside the tenant.
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var row = (await Db.QueryAsync(conn, "SELECT Status, IdentityProviderSubject FROM platform.[User] WHERE Id = @u", ("@u", userId))).Single();
        return ((string)row[0]!, (string?)row[1]);
    }

    private static async Task<IdentityAccount> CreateAccountAsync(IServiceProvider services, string email, bool confirmed = true)
    {
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var account = new IdentityAccount { UserName = email, Email = email, EmailConfirmed = confirmed, CreatedAt = DateTime.UtcNow };
        var result = await users.CreateAsync(account, Password);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Code)));
        return account;
    }

    private static async Task<InviteAcceptance> AcceptAsync(IServiceProvider services, string token, string password = Password)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<InviteService>().AcceptAsync(token, password, default);
    }

    private static async Task<IdentityAccount?> FindByEmailAsync(IServiceProvider services, string email)
    {
        await using var scope = services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByEmailAsync(email);
    }

    private static async Task<SqlException> SqlErrorAsync(Func<Task> action) => await Assert.ThrowsAnyAsync<SqlException>(action);

    [Fact]
    public async Task App_login_cannot_read_identity_schema()
    {
        foreach (var table in IdentityTables)
        {
            var e = await SqlErrorAsync(() => Db.ScalarAsync(Sql.AppConnectionString, $"SELECT COUNT(*) FROM [identity].[{table}]"));
            Assert.True(e.Number == 229, $"{table}: {e.Number} {e.Message}");
        }

        // Nor may it run the privileged link procedure.
        var link = await SqlErrorAsync(() => Db.ExecAsync(Sql.AppConnectionString,
            "EXEC platform.usp_AcceptInviteLink @InviteId = @i, @AccountId = @i", ("@i", Guid.NewGuid())));
        Assert.Equal(229, link.Number);
    }

    [Fact]
    public async Task Platform_login_cannot_read_identity_schema()
    {
        foreach (var table in IdentityTables)
        {
            var e = await SqlErrorAsync(() => Db.ScalarAsync(Sql.PlatformConnectionString, $"SELECT COUNT(*) FROM [identity].[{table}]"));
            Assert.True(e.Number == 229, $"{table}: {e.Number} {e.Message}");
        }

        var link = await SqlErrorAsync(() => Db.ExecAsync(Sql.PlatformConnectionString,
            "EXEC platform.usp_AcceptInviteLink @InviteId = @i, @AccountId = @i", ("@i", Guid.NewGuid())));
        Assert.Equal(229, link.Number);
    }

    [Fact]
    public async Task Identity_login_reaches_only_the_identity_schema()
    {
        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(Sql.IdentityConnectionString, "SELECT COUNT(*) FROM [identity].Account WHERE 1 = 0")));
        foreach (var sql in new[] { "SELECT COUNT(*) FROM platform.[User]", "SELECT COUNT(*) FROM platform.IdentityRoute", "SELECT COUNT(*) FROM security.TableAccess" })
        {
            var e = await SqlErrorAsync(() => Db.ScalarAsync(Sql.IdentityConnectionString, sql));
            Assert.True(e.Number == 229, $"{sql}: {e.Number} {e.Message}");
        }

        var create = await SqlErrorAsync(() => Db.ExecAsync(Sql.IdentityConnectionString,
            "DECLARE @t varbinary(32); EXEC [identity].usp_CreateInvite @UserId = @u, @RawToken = @t OUTPUT;", ("@u", Guid.NewGuid())));
        Assert.Equal(229, create.Number);
    }

    [Fact]
    public async Task Invite_then_accept_creates_account_and_links_user()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        Assert.Equal(32, Base64Url.DecodeFromChars(token).Length);

        await using var services = IdentityTestHost.Build(Sql);
        await using var scope = services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<InviteService>().AcceptAsync(token, Password, default);
        Assert.Equal(InviteAcceptanceStatus.Accepted, result.Status);
        var accountId = result.AccountId!.Value;

        // The connection that ran usp_AcceptInviteLink (which pins the invite's tenant) is not reused with that tenant.
        var db = scope.ServiceProvider.GetRequiredService<AccountsDbContext>();
        Assert.Null(await db.Database.SqlQueryRaw<Guid?>("SELECT TRY_CONVERT(uniqueidentifier, SESSION_CONTEXT(N'TenantId')) AS Value").SingleAsync());

        // usp_ResolveIdentity (dp_app, no tenant context) now routes the account to the user.
        var routes = await Db.QueryAsync(Sql.AppConnectionString, "EXEC platform.usp_ResolveIdentity @Subject = @s", ("@s", accountId.ToString("D")));
        var route = Assert.Single(routes);
        Assert.Equal(t, (Guid)route[0]!);
        Assert.Equal(u, (Guid)route[1]!);
        Assert.Equal(("Active", accountId.ToString("D")), await UserStateAsync(t, u));

        var account = await FindByEmailAsync(services, email.ToUpperInvariant());
        Assert.NotNull(account);
        Assert.Equal(accountId, account.Id);
        Assert.Equal(email, account.Email);
        Assert.True(account.EmailConfirmed);
        Assert.False(account.IsPlatformOperator);
        Assert.True(account.LockoutEnabled);

        // Email and user name are protected at rest; the raw token is never stored, only its hash.
        var raw = (await Db.QueryAsync(Sql.AdminConnectionString, "SELECT Email, UserName, NormalizedEmail FROM [identity].Account WHERE Id = @a", ("@a", accountId))).Single();
        Assert.All(raw, v => Assert.DoesNotContain(email, (string)v!, StringComparison.OrdinalIgnoreCase));
        var used = await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE TokenHash = @h", ("@h", Hash(token)));
        Assert.NotNull(used);
    }

    [Fact]
    public async Task Invite_token_is_single_use()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using var services = IdentityTestHost.Build(Sql);

        Assert.Equal(InviteAcceptanceStatus.Accepted, (await AcceptAsync(services, token)).Status);
        var again = await AcceptAsync(services, token, Password + "x");
        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, again.Status);
        Assert.Null(again.AccountId);

        // The database refuses a replay on its own, whatever the service checks first.
        var other = await CreateAccountAsync(services, NewEmail());
        var e = await SqlErrorAsync(async () =>
        {
            await using var conn = await Db.OpenAsync(Sql.IdentityConnectionString);
            await Db.ExecAsync(conn, AcceptLinkWithTheInvitationsFingerprint, ("@i", await InviteIdAsync(token)), ("@a", other.Id));
        });
        Assert.Equal(50046, e.Number);
        Assert.Equal("Active", (await UserStateAsync(t, u)).Status);

        // A user who already has an account cannot be invited again.
        await using var db = TenantScope.Create(Sql, t);
        var reinvite = await SqlErrorAsync(() => db.CreateInviteAsync(u, default));
        Assert.Equal(50045, reinvite.Number);
        Assert.NotNull(await FindByEmailAsync(services, email));
    }

    [Fact]
    public async Task Reinviting_revokes_the_earlier_invite()
    {
        var (t, u, _) = await InvitedUserAsync();
        var first = await InviteAsync(t, u);
        var second = await InviteAsync(t, u);
        await using var services = IdentityTestHost.Build(Sql);

        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, (await AcceptAsync(services, first)).Status);
        Assert.Equal(InviteAcceptanceStatus.Accepted, (await AcceptAsync(services, second)).Status);
    }

    [Fact]
    public async Task Expired_invite_is_rejected()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        var expires = (DateTime)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT ExpiresAt FROM [identity].Invite WHERE TokenHash = @h", ("@h", Hash(token))))!;
        Assert.InRange(expires, DateTime.UtcNow.AddDays(7).AddMinutes(-5), DateTime.UtcNow.AddDays(7).AddMinutes(5));

        await Db.ExecAsync(Sql.AdminConnectionString,
            "UPDATE [identity].Invite SET ExpiresAt = DATEADD(MINUTE, -1, SYSUTCDATETIME()) WHERE TokenHash = @h", ("@h", Hash(token)));
        await using var services = IdentityTestHost.Build(Sql);

        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, (await AcceptAsync(services, token)).Status);
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));

        var other = await CreateAccountAsync(services, NewEmail());
        var e = await SqlErrorAsync(async () =>
        {
            await using var conn = await Db.OpenAsync(Sql.IdentityConnectionString);
            await Db.ExecAsync(conn, AcceptLinkWithTheInvitationsFingerprint, ("@i", await InviteIdAsync(token)), ("@a", other.Id));
        });
        Assert.Equal(50046, e.Number);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public async Task Malformed_token_is_rejected()
    {
        await using var services = IdentityTestHost.Build(Sql);
        foreach (var token in new[] { "", "not base64!", Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)), Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)) })
            Assert.Equal(InviteAcceptanceStatus.InvalidInvite, (await AcceptAsync(services, token)).Status);
    }

    [Fact]
    public async Task Invite_for_user_in_other_tenant_is_rejected()
    {
        var a = await TenantAsync();
        var (_, userB, _) = await InvitedUserAsync();

        await using (var asA = TenantScope.Create(Sql, a))
            Assert.Equal(50041, (await SqlErrorAsync(() => asA.CreateInviteAsync(userB, default))).Number);

        await using (var none = TenantScope.Create(Sql, null))
            Assert.Equal(50040, (await SqlErrorAsync(() => none.CreateInviteAsync(userB, default))).Number);

        Assert.Equal(0, Convert.ToInt32(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u", ("@u", userB))));
    }

    [Fact]
    public async Task Accepting_with_a_tenant_context_is_refused()
    {
        var (t, u, _) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using var services = IdentityTestHost.Build(Sql);
        var account = await CreateAccountAsync(services, NewEmail());

        var e = await SqlErrorAsync(async () =>
        {
            await using var conn = await Db.OpenAsync(Sql.IdentityConnectionString, t);
            await Db.ExecAsync(conn, AcceptLinkWithTheInvitationsFingerprint, ("@i", await InviteIdAsync(token)), ("@a", account.Id));
        });
        Assert.Equal(50047, e.Number);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public async Task Duplicate_email_account_rejected()
    {
        var email = NewEmail();
        await using var services = IdentityTestHost.Build(Sql);
        await CreateAccountAsync(services, email.ToUpperInvariant());

        await using (var scope = services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var dup = await users.CreateAsync(new IdentityAccount { UserName = "x" + email, Email = email, CreatedAt = DateTime.UtcNow }, Password);
            Assert.Contains(dup.Errors, e => e.Code == "DuplicateEmail");
        }

        // An invite to an address that already has an account fails without linking or using up the invite.
        var (t, u, _) = await InvitedUserAsync(email: email);
        var token = await InviteAsync(t, u);
        var result = await AcceptAsync(services, token);
        Assert.Equal(InviteAcceptanceStatus.EmailInUse, result.Status);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
        Assert.Null(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE TokenHash = @h", ("@h", Hash(token))));
    }

    [Fact]
    public async Task Weak_password_rejected()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using var services = IdentityTestHost.Build(Sql);

        foreach (var weak in new[] { "Sh0rt!", "alllowercase-123", "ALLUPPERCASE-123", "NoDigitsHere-!!", "NoSymbols12345" })
        {
            var result = await AcceptAsync(services, token, weak);
            Assert.Equal(InviteAcceptanceStatus.PasswordRejected, result.Status);
            Assert.NotEmpty(result.Errors);
            Assert.Null(await FindByEmailAsync(services, email));
        }

        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
        Assert.Equal(InviteAcceptanceStatus.Accepted, (await AcceptAsync(services, token)).Status);
    }

    [Theory]
    [InlineData("o'brien.{0}@dealer.example")]
    [InlineData("zoë.{0}@dealer.example")]
    [InlineData("first+tag.{0}@dealer.example")]
    public async Task Invite_with_valid_unusual_address_is_accepted(string pattern)
    {
        var email = string.Format(System.Globalization.CultureInfo.InvariantCulture, pattern, Guid.NewGuid().ToString("N")[..8]);
        var (t, u, _) = await InvitedUserAsync(email: email);
        await using var services = IdentityTestHost.Build(Sql);
        var result = await AcceptAsync(services, await InviteAsync(t, u));
        Assert.True(result.Succeeded, $"{result.Status}: {string.Join("; ", result.Errors.Select(e => e.Code))}");
        Assert.Equal(email, (await FindByEmailAsync(services, email))!.Email);
    }

    [Fact]
    public async Task Longest_allowed_address_is_accepted_and_longer_is_an_invalid_invite_not_a_password_problem()
    {
        await using var services = IdentityTestHost.Build(Sql);
        static string Address(int bytes) { var domain = "@dealer.example"; return "u" + Guid.NewGuid().ToString("N") + new string('a', bytes - 33 - domain.Length) + domain; }

        var longest = Address(IdentityAccount.MaxEmailBytes);
        Assert.Equal(254, longest.Length);
        var (t1, u1, _) = await InvitedUserAsync(email: longest);
        Assert.Equal(InviteAcceptanceStatus.Accepted, (await AcceptAsync(services, await InviteAsync(t1, u1))).Status);
        Assert.NotNull(await FindByEmailAsync(services, longest));

        var tooLong = Address(IdentityAccount.MaxEmailBytes + 1);
        var (t2, u2, _) = await InvitedUserAsync(email: tooLong);
        var token = await InviteAsync(t2, u2);
        var result = await AcceptAsync(services, token);
        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, result.Status);
        Assert.Contains(result.Errors, e => e.Code == AccountValidator.EmailTooLongCode);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t2, u2));
    }

    [Fact]
    public async Task Account_creation_is_rolled_back_when_linking_fails()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);

        // The user stops awaiting the invite after it was sent: the service's own checks on the invite pass, the account is created,
        // then usp_AcceptInviteLink refuses (50046) and the whole operation must roll back.
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(conn, "UPDATE platform.[User] SET Status = N'Disabled' WHERE Id = @u", ("@u", u));

        await using var services = IdentityTestHost.Build(Sql);
        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, (await AcceptAsync(services, token)).Status);
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Null(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE TokenHash = @h", ("@h", Hash(token))));
        Assert.Equal(("Disabled", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public async Task Identity_login_cannot_write_invites_directly()
    {
        Assert.NotNull(await Db.ScalarAsync(Sql.IdentityConnectionString, "SELECT COUNT(*) FROM [identity].Invite"));
        foreach (var sql in new[]
                 {
                     "INSERT [identity].Invite (Id, TokenHash, TenantId, UserId, EmailFingerprint, ExpiresAt, CreatedAt) VALUES (NEWID(), 0x01, NEWID(), NEWID(), 0x00, SYSUTCDATETIME(), SYSUTCDATETIME())",
                     "UPDATE [identity].Invite SET UsedAt = NULL WHERE 1 = 0",
                     "DELETE [identity].Invite WHERE 1 = 0",
                 })
        {
            var e = await SqlErrorAsync(() => Db.ExecAsync(Sql.IdentityConnectionString, sql));
            Assert.True(e.Number == 229, $"{sql}: {e.Number} {e.Message}");
        }
    }

    [Fact]
    public async Task Personal_data_key_ring_does_not_cache_a_failed_load()
    {
        // A separate database holding only the account tables, so key "1" does not exist yet.
        var name = "DealerPlatform_KeyRing_" + Guid.NewGuid().ToString("N")[..8];
        var master = new SqlConnectionStringBuilder(Sql.AdminConnectionString) { InitialCatalog = "master" }.ConnectionString;
        var target = new SqlConnectionStringBuilder(Sql.AdminConnectionString) { InitialCatalog = name }.ConnectionString;
        await Db.ExecAsync(master, $"CREATE DATABASE [{name}]");
        try
        {
            var services = new ServiceCollection();
            services.AddDbContext<AccountsDbContext>(o => o.UseSqlServer(target));
            await using var provider = services.BuildServiceProvider();
            await using (var scope = provider.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<AccountsDbContext>().Database.EnsureCreatedAsync();

            var ring = new PersonalDataKeyRing(provider.GetRequiredService<IServiceScopeFactory>(),
                new EphemeralDataProtectionProvider(), TimeProvider.System);

            // The insert fails for a reason other than a lost race (a CHECK violation), so there is no key "1": refuse, and retry next time.
            await Db.ExecAsync(target, "ALTER TABLE [identity].PersonalDataKey ADD CONSTRAINT CK_Test_Fail CHECK (1 = 0);");
            Assert.ThrowsAny<Exception>(() => ring.CurrentKeyId);
            Assert.ThrowsAny<Exception>(() => ring.GetAllKeyIds().ToList());

            await Db.ExecAsync(target, "ALTER TABLE [identity].PersonalDataKey DROP CONSTRAINT CK_Test_Fail;");
            Assert.Equal(PersonalDataKeyRing.InitialKeyId, ring.CurrentKeyId);
            Assert.Equal([PersonalDataKeyRing.InitialKeyId], ring.GetAllKeyIds());
        }
        finally
        {
            SqlConnection.ClearAllPools();
            await Db.ExecAsync(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }
    }

    [Fact]
    public async Task Lockout_after_five_failures()
    {
        await using var services = IdentityTestHost.Build(Sql);
        var account = await CreateAccountAsync(services, NewEmail());
        Assert.True(account.LockoutEnabled);

        await using var scope = services.CreateAsyncScope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<IdentityAccount>>();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
        var user = (await users.FindByIdAsync(account.Id.ToString()))!;

        for (var i = 1; i <= 4; i++)
        {
            var r = await signIn.CheckPasswordSignInAsync(user, "Wrong-Password-1", lockoutOnFailure: true);
            Assert.False(r.Succeeded);
            Assert.False(r.IsLockedOut, $"locked out after {i} failures");
        }

        Assert.True((await signIn.CheckPasswordSignInAsync(user, "Wrong-Password-1", lockoutOnFailure: true)).IsLockedOut);
        Assert.True((await signIn.CheckPasswordSignInAsync(user, Password, lockoutOnFailure: true)).IsLockedOut);
        var end = await users.GetLockoutEndDateAsync(user);
        Assert.NotNull(end);
        Assert.InRange(end.Value, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
    }

    [Fact]
    public async Task Unconfirmed_account_cannot_sign_in()
    {
        await using var services = IdentityTestHost.Build(Sql);
        var account = await CreateAccountAsync(services, NewEmail(), confirmed: false);
        await using var scope = services.CreateAsyncScope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInManager<IdentityAccount>>();
        var user = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByIdAsync(account.Id.ToString()))!;
        Assert.True((await signIn.CheckPasswordSignInAsync(user, Password, lockoutOnFailure: true)).IsNotAllowed);
    }

    [Fact]
    public async Task Authenticator_key_stored_protected()
    {
        string key;
        string[] codes;
        Guid id;
        await using (var services = IdentityTestHost.Build(Sql))
        {
            id = (await CreateAccountAsync(services, NewEmail())).Id;
            await using var scope = services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var user = (await users.FindByIdAsync(id.ToString()))!;
            Assert.True((await users.ResetAuthenticatorKeyAsync(user)).Succeeded);
            key = (await users.GetAuthenticatorKeyAsync(user))!;
            codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.ToArray();
        }

        Assert.False(string.IsNullOrEmpty(key));
        var rawKey = (string)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT Value FROM [identity].AccountToken WHERE UserId = @u AND Name = N'AuthenticatorKey'", ("@u", id)))!;
        Assert.NotEqual(key, rawKey);
        Assert.DoesNotContain(key, rawKey, StringComparison.OrdinalIgnoreCase);
        var rawCodes = (string)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT Value FROM [identity].AccountToken WHERE UserId = @u AND Name = N'RecoveryCodes'", ("@u", id)))!;
        Assert.All(codes, c => Assert.DoesNotContain(c, rawCodes, StringComparison.OrdinalIgnoreCase));

        // Another instance (sharing the key ring through the database) reads the same key back.
        await using (var services = IdentityTestHost.Build(Sql))
        {
            await using var scope = services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            Assert.Equal(key, await users.GetAuthenticatorKeyAsync((await users.FindByIdAsync(id.ToString()))!));
        }
    }

    [Fact]
    public async Task Data_protection_keys_are_encrypted_at_rest()
    {
        string protectedPayload;
        await using (var services = IdentityTestHost.Build(Sql))
            protectedPayload = services.GetRequiredService<IDataProtectionProvider>().CreateProtector("tests").Protect("cookie payload");

        var xml = (await Db.QueryAsync(Sql.AdminConnectionString, "SELECT Xml FROM [identity].DataProtectionKey")).Select(r => (string)r[0]!).ToList();
        Assert.NotEmpty(xml);
        Assert.All(xml, x =>
        {
            Assert.DoesNotContain("<masterKey", x);
            Assert.Contains("encryptedSecret", x);
            Assert.Contains(nameof(KekXmlDecryptor), x);
        });

        // A second instance (a second API node) unprotects what the first protected: the ring is shared through the database.
        await using (var services = IdentityTestHost.Build(Sql))
            Assert.Equal("cookie payload", services.GetRequiredService<IDataProtectionProvider>().CreateProtector("tests").Unprotect(protectedPayload));
    }

    [Fact]
    public async Task Invite_table_unreadable_by_app_login_but_proc_works()
    {
        var (t, u, email) = await InvitedUserAsync();

        await using (var conn = await Db.OpenAsync(Sql.AppConnectionString, t))
        {
            Assert.Equal(229, (await SqlErrorAsync(() => Db.ScalarAsync(conn, "SELECT COUNT(*) FROM [identity].Invite"))).Number);
            Assert.Equal(229, (await SqlErrorAsync(() => Db.ExecAsync(conn, "DELETE [identity].Invite"))).Number);
        }

        var token = await InviteAsync(t, u);
        var raw = Base64Url.DecodeFromChars(token);
        var row = (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT TenantId, UserId, TokenHash, UsedAt, EmailFingerprint FROM [identity].Invite WHERE TokenHash = @h", ("@h", SHA256.HashData(raw)))).Single();
        Assert.Equal(t, (Guid)row[0]!);
        Assert.Equal(u, (Guid)row[1]!);
        // People data encryption: no address in an invitation (the column is gone since Task 8), its person's fingerprint instead.
        Assert.Equal(await TestPeople.Fingerprints(Sql).OfAsync(t, email, default), (byte[])row[4]!);
        Assert.Null(row[3]);

        // The raw token is in no column of the table.
        var all = await Db.QueryAsync(Sql.AdminConnectionString, "SELECT * FROM [identity].Invite WHERE UserId = @u", ("@u", u));
        Assert.DoesNotContain(all.SelectMany(r => r), v => v is byte[] b && b.AsSpan().SequenceEqual(raw));

        // dp_platform (the operator console) can create invites too.
        await using var asPlatform = TenantScope.Create(Sql, t, connectionString: Sql.PlatformConnectionString);
        Assert.NotEqual(token, await asPlatform.CreateInviteAsync(u, default));
    }

    [Fact]
    public async Task Create_operator_cli_refuses_cleanly_when_the_local_kek_is_not_allowed()
    {
        // M8: no DOTNET_ENVIRONMENT means Production, where the local KEK refuses to start: exit code 3 and a clear message,
        // before anything is changed, instead of an unhandled exception after "Database migrated.".
        var email = NewEmail();
        var env = new Dictionary<string, string?>
        {
            [MigratorCli.OperatorPasswordVariable] = Password,
            ["Encryption__LocalKek"] = IdentityTestHost.Kek,
        };
        var (output, error) = (new StringWriter(), new StringWriter());

        var code = await MigratorCli.RunAsync([Sql.AdminConnectionString, "--create-operator", email], k => env.GetValueOrDefault(k), output, error);

        Assert.Equal(3, code);
        Assert.Contains("key-encryption key", error.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Security__AllowLocalKek", error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Database migrated", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(IdentityTestHost.Kek, output + error.ToString());
        Assert.DoesNotContain(Password, output + error.ToString());
        await using var services = IdentityTestHost.Build(Sql);
        await using var scope = services.CreateAsyncScope();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByEmailAsync(email));
    }

    /// <summary>
    /// The command runs the whole migrator, so it runs on a database of its own (people data encryption Task 6: a migrator run converts every
    /// person it sees, and the shared database holds people other tests left plain or broken on purpose).
    /// </summary>
    [Fact]
    public async Task Create_operator_cli_creates_operator_account()
    {
        var email = NewEmail();
        var env = new Dictionary<string, string?>
        {
            [MigratorCli.OperatorPasswordVariable] = Password,
            ["Encryption__LocalKek"] = IdentityTestHost.Kek,
            ["DOTNET_ENVIRONMENT"] = IdentityTestHost.EnvironmentName,
        };
        await using var database = await ScratchDatabase.CreateAsync(Sql, "Operator");

        // Refused before anything is written: missing or weak password.
        foreach (var bad in new string?[] { null, "weakpassword" })
        {
            var badEnv = new Dictionary<string, string?>(env) { [MigratorCli.OperatorPasswordVariable] = bad };
            var (badOut, badErr) = (new StringWriter(), new StringWriter());
            Assert.Equal(3, await MigratorCli.RunAsync([database.ConnectionString, "--create-operator", email], k => badEnv.GetValueOrDefault(k), badOut, badErr));
            if (bad is not null)
                Assert.DoesNotContain(bad, badOut + badErr.ToString());
        }

        var (output, error) = (new StringWriter(), new StringWriter());
        var code = await MigratorCli.RunAsync([database.ConnectionString, "--create-operator", email], k => env.GetValueOrDefault(k), output, error);
        Assert.True(code == 0, error.ToString());
        Assert.DoesNotContain(Password, output + error.ToString());

        await using (var services = IdentityTestHost.Build(Sql, accountStore: database.ConnectionString))
        {
            await using var scope = services.CreateAsyncScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>();
            var created = await users.FindByEmailAsync(email);
            Assert.NotNull(created);
            Assert.True(created.IsPlatformOperator);
            Assert.True(created.EmailConfirmed);
            Assert.True(created.LockoutEnabled);
            Assert.True(await users.CheckPasswordAsync(created, Password));
            Assert.Empty(await Db.QueryAsync(database.ConnectionString, "EXEC platform.usp_ResolveIdentity @Subject = @s", ("@s", created.Id.ToString("D"))));
        }

        // The same address cannot be created twice; the refusal names no address, and the database was migrated in full first.
        var (againOut, againErr) = (new StringWriter(), new StringWriter());
        Assert.Equal(3, await MigratorCli.RunAsync([database.ConnectionString, "--create-operator", email], k => env.GetValueOrDefault(k), againOut, againErr));
        Assert.Contains("DuplicateUserName.", againErr.ToString(), StringComparison.Ordinal);
        Assert.Contains("The database was migrated in full.", againErr.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(email, againOut + againErr.ToString(), StringComparison.OrdinalIgnoreCase);

        // An operator account (made here without the migrator, on the shared database) can never be linked to a tenant user.
        var operatorEmail = NewEmail();
        Assert.True((await OperatorAccounts.CreateAsync(Sql.AdminConnectionString, operatorEmail, Password, k => env.GetValueOrDefault(k))).Succeeded);
        IdentityAccount account;
        await using (var services = IdentityTestHost.Build(Sql))
        await using (var scope = services.CreateAsyncScope())
            account = (await scope.ServiceProvider.GetRequiredService<UserManager<IdentityAccount>>().FindByEmailAsync(operatorEmail))!;
        Assert.True(account.IsPlatformOperator);

        var (t, u, _) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        var e = await SqlErrorAsync(async () =>
        {
            await using var conn = await Db.OpenAsync(Sql.IdentityConnectionString);
            await Db.ExecAsync(conn, AcceptLinkWithTheInvitationsFingerprint, ("@i", await InviteIdAsync(token)), ("@a", account.Id));
        });
        Assert.Equal(50046, e.Number);
    }

    // ---------------------------------------------------------------- final review A1: the acceptance as a deadlock victim

    /// <summary>Runs <see cref="BeforeLink"/> just before the acceptance calls <c>platform.usp_AcceptInviteLink</c> (each attempt).</summary>
    private sealed class BeforeLinkHook : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public Func<Task>? BeforeLink { get; set; }

        public int Links { get; private set; }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("usp_AcceptInviteLink", StringComparison.Ordinal))
            {
                Links++;
                if (BeforeLink is { } hook)
                    await hook();
            }
            return result;
        }
    }

    /// <summary>
    /// A People change of the invited person at the moment of acceptance, taking its locks in the other order: it holds the person's row (with
    /// a high deadlock priority), and once the acceptance waits for that row it asks for the invitation row the acceptance holds. SQL Server
    /// then picks the acceptance as the victim, deterministically. The change itself alters nothing and commits.
    /// </summary>
    private async Task<Task> PeopleChangeThatDeadlocksTheAcceptanceAsync(Guid tenantId, Guid userId, Guid inviteId)
    {
        var connection = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var spid = Convert.ToInt32(await Db.ScalarAsync(connection, "SELECT @@SPID"), System.Globalization.CultureInfo.InvariantCulture);
        var tx = (SqlTransaction)await connection.BeginTransactionAsync();
        async Task ExecAsync(string sql, params (string Name, object Value)[] args)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandText = sql;
            foreach (var (name, value) in args)
                command.Parameters.AddWithValue(name, value);
            await command.ExecuteNonQueryAsync();
        }
        await ExecAsync("SET DEADLOCK_PRIORITY HIGH");
        await ExecAsync("SELECT 1 FROM platform.[User] WITH (UPDLOCK, ROWLOCK) WHERE TenantId = @t AND Id = @u", ("@t", tenantId), ("@u", userId));
        return Task.Run(async () =>
        {
            try
            {
                await using (var watcher = await Db.OpenAsync(Sql.AdminConnectionString))
                {
                    for (var i = 0; ; i++)
                    {
                        if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                            break;
                        if (i >= 600)
                            throw new TimeoutException("The acceptance never waited for the People change.");
                        await Task.Delay(50);
                    }
                }
                await ExecAsync("UPDATE [identity].Invite SET ExpiresAt = ExpiresAt WHERE Id = @i", ("@i", inviteId));
                await tx.CommitAsync();
            }
            finally
            {
                await tx.DisposeAsync();
                await connection.DisposeAsync();
            }
        });
    }

    [Fact]
    public async Task An_acceptance_that_loses_a_deadlock_runs_again_from_the_start_and_succeeds()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        var inviteId = await InviteIdAsync(token);
        var hook = new BeforeLinkHook();
        var changes = new List<Task>();
        hook.BeforeLink = async () =>
        {
            hook.BeforeLink = null; // the first attempt only
            changes.Add(await PeopleChangeThatDeadlocksTheAcceptanceAsync(t, u, inviteId));
        };
        await using var services = IdentityTestHost.Build(Sql, configure: s => s.ConfigureDbContext<AccountsDbContext>(o => o.AddInterceptors(hook)));

        var result = await AcceptAsync(services, token);
        await Task.WhenAll(changes);

        Assert.Equal(InviteAcceptanceStatus.Accepted, result.Status);
        Assert.Equal(2, hook.Links);
        Assert.Equal(("Active", result.AccountId!.Value.ToString("D")), await UserStateAsync(t, u));
        // One account for the address: the first attempt's was rolled back with it.
        Assert.Equal(result.AccountId, (await FindByEmailAsync(services, email))!.Id);
        Assert.Equal(1, (int)(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT COUNT(*) FROM [identity].Account WHERE Id = @a", ("@a", result.AccountId)))!);
    }

    [Fact]
    public async Task An_acceptance_that_loses_a_deadlock_twice_is_refused_as_an_invalid_invitation_and_changes_nothing()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        var inviteId = await InviteIdAsync(token);
        var hook = new BeforeLinkHook();
        var changes = new List<Task>();
        hook.BeforeLink = async () => changes.Add(await PeopleChangeThatDeadlocksTheAcceptanceAsync(t, u, inviteId));
        await using var services = IdentityTestHost.Build(Sql, configure: s => s.ConfigureDbContext<AccountsDbContext>(o => o.AddInterceptors(hook)));

        var result = await AcceptAsync(services, token);
        await Task.WhenAll(changes);

        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, result.Status);
        Assert.Null(result.AccountId);
        Assert.Equal(2, hook.Links); // once again, not more
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Null(await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT UsedAt FROM [identity].Invite WHERE Id = @i", ("@i", inviteId)));
    }

    // ---------------------------------------------------------------- people data encryption Task 3: acceptance through the directory

    /// <summary>Runs <see cref="AfterInviteLock"/> once the acceptance's transaction holds the invitation row (each attempt).</summary>
    private sealed class AfterInviteLockHook : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public Func<Task>? AfterInviteLock { get; set; }

        public override async ValueTask<System.Data.Common.DbDataReader> ReaderExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData,
            System.Data.Common.DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("WITH (UPDLOCK, ROWLOCK) WHERE TokenHash", StringComparison.Ordinal) && AfterInviteLock is { } hook)
            {
                AfterInviteLock = null; // the first attempt only
                await hook();
            }
            return result;
        }
    }

    /// <summary>Waits (bounded polling) until <paramref name="spid"/>'s request is blocked by another session.</summary>
    private async Task WaitUntilBlockedAsync(int spid)
    {
        await using var watcher = await Db.OpenAsync(Sql.AdminConnectionString);
        for (var i = 0; ; i++)
        {
            if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE session_id = @s AND blocking_session_id <> 0", ("@s", spid)))! > 0)
                return;
            if (i >= 600)
                throw new TimeoutException("The session never waited.");
            await Task.Delay(50);
        }
    }

    /// <summary>Waits (bounded polling) until some request is blocked by <paramref name="spid"/>.</summary>
    private async Task WaitUntilBlockingAsync(int spid)
    {
        await using var watcher = await Db.OpenAsync(Sql.AdminConnectionString);
        for (var i = 0; ; i++)
        {
            if ((int)(await Db.ScalarAsync(watcher, "SELECT COUNT(*) FROM sys.dm_exec_requests WHERE blocking_session_id = @s", ("@s", spid)))! > 0)
                return;
            if (i >= 600)
                throw new TimeoutException("Nothing waited for the session.");
            await Task.Delay(50);
        }
    }

    private async Task<(SqlConnection Connection, SqlTransaction Tx, int Spid)> PeopleWriteAsync(Guid tenantId)
    {
        var connection = await Db.OpenAsync(Sql.AdminConnectionString, tenantId);
        var spid = Convert.ToInt32(await Db.ScalarAsync(connection, "SELECT @@SPID"), System.Globalization.CultureInfo.InvariantCulture);
        await Db.ExecAsync(connection, "SET DEADLOCK_PRIORITY HIGH");
        return (connection, (SqlTransaction)await connection.BeginTransactionAsync(), spid);
    }

    private static async Task ExecAsync(SqlConnection connection, SqlTransaction tx, string sql, params (string Name, object Value)[] args)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in args)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Acceptance_does_not_deadlock_with_a_send_again_of_the_same_person()
    {
        // The person's invitation was withdrawn; at the moment of acceptance of the old link, "invite again" runs as a People write does:
        // it holds the person (changing them back to Invited), then asks for the invitations of the person, one of which the acceptance holds.
        // The acceptance read the person before its transaction, so this is a deadlock SQL Server sees (and resolves), never a wait across
        // two sessions of the application that nothing resolves.
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(conn, "UPDATE platform.[User] SET Status = N'Disabled' WHERE Id = @u", ("@u", u));
        Task? inviteAgain = null;
        var hook = new AfterInviteLockHook();
        hook.AfterInviteLock = async () =>
        {
            var (connection, tx, spid) = await PeopleWriteAsync(t);
            await ExecAsync(connection, tx, "UPDATE platform.[User] SET Status = N'Invited' WHERE TenantId = @t AND Id = @u", ("@t", t), ("@u", u));
            inviteAgain = Task.Run(async () =>
            {
                try
                {
                    await ExecAsync(connection, tx, "DECLARE @r varbinary(32); EXEC [identity].usp_CreateInviteV2 @UserId = @u, @RawToken = @r OUTPUT;", ("@u", u));
                    await tx.CommitAsync();
                }
                finally
                {
                    await tx.DisposeAsync();
                    await connection.DisposeAsync();
                }
            });
            await WaitUntilBlockedAsync(spid);
        };
        await using var services = IdentityTestHost.Build(Sql, configure: s => s.ConfigureDbContext<AccountsDbContext>(o => o.AddInterceptors(hook)));

        // Bounded: a wait nothing resolves would only end at the 30 s command timeout.
        var result = await AcceptAsync(services, token).WaitAsync(TimeSpan.FromSeconds(25));
        await inviteAgain!.WaitAsync(TimeSpan.FromSeconds(25));

        // The acceptance lost the deadlock, ran again and found its link replaced by the new invitation.
        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, result.Status);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Equal(1, Convert.ToInt32(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].Invite WHERE UserId = @u AND UsedAt IS NULL", ("@u", u))));
    }

    [Fact]
    public async Task Acceptance_does_not_deadlock_with_a_rename_of_the_same_person()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        Task? rename = null;
        var hook = new AfterInviteLockHook();
        hook.AfterInviteLock = async () =>
        {
            // A rename holds the person (People lock, UPDLOCK, the update) until it commits; it never asks for an invitation.
            var (connection, tx, spid) = await PeopleWriteAsync(t);
            await ExecAsync(connection, tx, "UPDATE platform.[User] SET Status = Status WHERE TenantId = @t AND Id = @u", ("@t", t), ("@u", u));
            rename = Task.Run(async () =>
            {
                try
                {
                    await WaitUntilBlockingAsync(spid);
                    await tx.CommitAsync();
                }
                finally
                {
                    await tx.DisposeAsync();
                    await connection.DisposeAsync();
                }
            });
        };
        await using var services = IdentityTestHost.Build(Sql, configure: s => s.ConfigureDbContext<AccountsDbContext>(o => o.AddInterceptors(hook)));

        var result = await AcceptAsync(services, token).WaitAsync(TimeSpan.FromSeconds(25));
        await rename!.WaitAsync(TimeSpan.FromSeconds(25));

        Assert.Equal(InviteAcceptanceStatus.Accepted, result.Status);
        Assert.Equal(("Active", result.AccountId!.Value.ToString("D")), await UserStateAsync(t, u));
        Assert.Equal(result.AccountId, (await FindByEmailAsync(services, email))!.Id);
    }

    [Fact]
    public async Task Acceptance_with_a_person_whose_address_does_not_decrypt_is_invalid_invite_and_creates_no_account()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(conn, """
                UPDATE platform.[User] SET EmailEncrypted = SUBSTRING(EmailEncrypted, 1, 20)
                    + CAST(CAST(SUBSTRING(EmailEncrypted, 21, 1) AS tinyint) ^ 1 AS binary(1)) + SUBSTRING(EmailEncrypted, 22, 8000)
                WHERE Id = @u
                """, ("@u", u));
        await using var services = IdentityTestHost.Build(Sql);

        var result = await AcceptAsync(services, token);

        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, result.Status);
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public async Task Acceptance_with_a_fingerprint_key_that_does_not_unwrap_is_invalid_invite_and_creates_no_account()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using (var conn = await Db.OpenAsync(Sql.AdminConnectionString, t))
            Assert.Equal(1, await Db.ExecAsync(conn,
                "UPDATE platform.TenantFingerprintKey SET WrappedKey = CAST(REVERSE(WrappedKey) AS varbinary(512)) WHERE TenantId = @t", ("@t", t)));
        await using var services = IdentityTestHost.Build(Sql); // a new people core: nothing cached

        var result = await AcceptAsync(services, token);

        Assert.Equal(InviteAcceptanceStatus.InvalidInvite, result.Status);
        Assert.Null(await FindByEmailAsync(services, email));
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public async Task Acceptance_never_creates_a_fingerprint_key()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        await using var services = IdentityTestHost.Build(Sql);
        await using var conn = await Db.OpenAsync(Sql.AdminConnectionString, t);
        const string keys = "SELECT COUNT(*) FROM platform.TenantFingerprintKey WHERE TenantId = @t";
        Assert.Equal(1, (int)(await Db.ScalarAsync(conn, keys, ("@t", t)))!);

        var result = await AcceptAsync(services, token);

        Assert.Equal(InviteAcceptanceStatus.Accepted, result.Status);
        Assert.Equal(result.AccountId, (await FindByEmailAsync(services, email))!.Id);
        Assert.Equal(1, (int)(await Db.ScalarAsync(conn, keys, ("@t", t)))!);
    }

    [Fact]
    public async Task An_invitation_carries_the_persons_fingerprint_and_acceptance_with_another_fingerprint_is_refused()
    {
        var (t, u, email) = await InvitedUserAsync();
        var token = await InviteAsync(t, u);
        var fingerprint = await TestPeople.Fingerprints(Sql).OfAsync(t, email, default);
        Assert.Equal(fingerprint, await Db.ScalarAsync(Sql.AdminConnectionString, "SELECT EmailFingerprint FROM [identity].Invite WHERE UserId = @u", ("@u", u)) as byte[]);

        // The procedure itself, given another address's fingerprint: refused (50046) and nothing changes.
        await using var services = IdentityTestHost.Build(Sql);
        var other = await CreateAccountAsync(services, NewEmail());
        var e = await SqlErrorAsync(async () =>
        {
            await using var conn = await Db.OpenAsync(Sql.IdentityConnectionString);
            await Db.ExecAsync(conn, "EXEC platform.usp_AcceptInviteLinkV2 @InviteId = @i, @AccountId = @a, @EmailFingerprint = @f",
                ("@i", await InviteIdAsync(token)), ("@a", other.Id), ("@f", await TestPeople.Fingerprints(Sql).OfAsync(t, NewEmail(), default)));
        });
        Assert.Equal(50046, e.Number);
        Assert.Equal(("Invited", (string?)null), await UserStateAsync(t, u));
    }

    [Fact]
    public void Accounts_model_has_no_pending_changes()
    {
        using var db = new AccountsDbContext(new DbContextOptionsBuilder<AccountsDbContext>().UseSqlServer(Sql.AdminConnectionString).Options);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Logging_email_sender_logs_only_the_kind()
    {
        var logger = new ListLogger();
        var sender = new LoggingAccountEmailSender(logger);
        await sender.SendAsync(new AccountEmail(AccountEmailKind.Invite, "Jane.Doe@Dealer.Example", "https://app.example/invite?token=SECRET"), default);
        var line = Assert.Single(logger.Lines);
        Assert.Contains("Invite", line);
        // People data encryption, Task 2 (spec E8): no part of the address, not even the mail domain.
        Assert.DoesNotContain("dealer", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Jane", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SECRET", line);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<LoggingAccountEmailSender>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (state is IEnumerable<KeyValuePair<string, object?>> values ? " " + string.Join(" ", values.Select(v => v.Key + "=" + v.Value)) : ""));
    }
}
