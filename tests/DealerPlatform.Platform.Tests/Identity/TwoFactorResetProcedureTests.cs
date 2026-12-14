using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Platform.Tests.Identity;

/// <summary>
/// Account recovery Task 1: <c>identity.usp_ResetTwoFactor</c> through <see cref="TwoFactorReset.ResetAsync"/> on the app login, bound to a
/// dealership. It reaches only the person of that dealership whose link the route maps back to exactly them, never an operator's account,
/// and it commits or rolls back with the caller's transaction. Accounts are made through the real invitation and enrolment endpoints.
/// </summary>
[Collection("platform")]
public sealed class TwoFactorResetProcedureTests(PlatformFixture platform) : IAsyncLifetime
{
    private readonly ApiFactory _api = new(platform);

    private SqlServerFixture Sql => platform.Sql;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _api.DisposeAsync();

    private async Task<Guid> TenantAsync() => (await TestData.SeedTenantAsync(Sql, "ResetProc " + Guid.NewGuid().ToString("N")[..10])).TenantId;

    private async Task<(Guid UserId, Guid AccountId)> JoinedAsync(Guid tenantId)
    {
        var user = await TestSignIn.CreateAsync(Sql, _api.NewClient, tenantId, _api.Time);
        await using var connection = await Db.OpenAsync(Sql.AdminConnectionString, tenantId); // RLS: the dealership in the session context
        var subject = (string)(await Db.ScalarAsync(connection,
            "SELECT IdentityProviderSubject FROM platform.[User] WHERE Id = @u", ("@u", user.UserId)))!;
        return (user.UserId, Guid.Parse(subject));
    }

    private async Task<string> AccountStateAsync(Guid accountId)
    {
        var row = (await Db.QueryAsync(Sql.AdminConnectionString, """
            SELECT a.TwoFactorEnabled, a.SecurityStamp, a.ConcurrencyStamp, a.PasswordHash, a.IsPlatformOperator,
                   (SELECT STRING_AGG(t.LoginProvider + N'/' + t.Name + N'=' + ISNULL(t.Value, N''), N',') WITHIN GROUP (ORDER BY t.LoginProvider, t.Name)
                    FROM [identity].AccountToken t WHERE t.UserId = a.Id)
            FROM [identity].Account a WHERE a.Id = @a
            """, ("@a", accountId))).Single();
        return string.Join("|", row.Select(v => v?.ToString() ?? "null"));
    }

    private async Task<TwoFactorResetOutcome> ResetAsync(Guid tenantId, Guid userId)
    {
        await using var db = TenantScope.Create(Sql, tenantId);
        return await db.ResetAsync(userId, default);
    }

    [Fact]
    public async Task It_resets_this_dealerships_joined_person_and_answers_not_joined_for_one_who_never_joined()
    {
        var t = await TenantAsync();
        var (userId, accountId) = await JoinedAsync(t);
        var before = await AccountStateAsync(accountId);
        var (invited, _) = await TestSignIn.CreateInvitedUserAsync(Sql, t);

        Assert.Equal(TwoFactorResetOutcome.NotJoined, await ResetAsync(t, invited));
        Assert.Equal(before, await AccountStateAsync(accountId));
        Assert.Equal(TwoFactorResetOutcome.Reset, await ResetAsync(t, userId));

        var row = (await Db.QueryAsync(Sql.AdminConnectionString,
            "SELECT TwoFactorEnabled, (SELECT COUNT(*) FROM [identity].AccountToken WHERE UserId = @a AND LoginProvider = N'[AspNetUserStore]') FROM [identity].Account WHERE Id = @a",
            ("@a", accountId))).Single();
        Assert.Equal((false, 0), ((bool)row[0]!, (int)row[1]!));
        // The authenticator's last-used step (replay protection) stays.
        Assert.Equal(1, (int)(await Db.ScalarAsync(Sql.AdminConnectionString,
            "SELECT COUNT(*) FROM [identity].AccountToken WHERE UserId = @a AND LoginProvider = N'[DealerPlatform]' AND Name = N'TotpLastStep'", ("@a", accountId)))!);
    }

    [Fact]
    public async Task Another_dealerships_person_is_not_found_and_nothing_of_theirs_changes()
    {
        var mine = await TenantAsync();
        var theirs = await TenantAsync();
        var (userId, accountId) = await JoinedAsync(theirs);
        var before = await AccountStateAsync(accountId);

        Assert.Equal(TwoFactorResetOutcome.NotFound, await ResetAsync(mine, userId));
        Assert.Equal(before, await AccountStateAsync(accountId));
    }

    [Fact]
    public async Task A_route_that_points_elsewhere_or_is_missing_a_link_to_no_account_and_an_operators_account_are_refused_and_nothing_changes()
    {
        var t = await TenantAsync();
        var other = await TenantAsync();
        var (userId, accountId) = await JoinedAsync(t);
        var subject = accountId.ToString("D");
        var before = await AccountStateAsync(accountId);

        async Task RefusedAsync(string why)
        {
            Assert.True(TwoFactorResetOutcome.AccountRefused == await ResetAsync(t, userId), why);
            Assert.True(before == await AccountStateAsync(accountId), why);
        }

        // The route sends the link to another person of this dealership, then to another dealership.
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.IdentityRoute SET UserId = @x WHERE IdentityProviderSubject = @s",
            ("@x", Guid.NewGuid()), ("@s", subject));
        await RefusedAsync("route to another person");
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE platform.IdentityRoute SET UserId = @u, TenantId = @o WHERE IdentityProviderSubject = @s",
            ("@u", userId), ("@o", other), ("@s", subject));
        await RefusedAsync("route to another dealership");
        await Db.ExecAsync(Sql.AdminConnectionString, "DELETE platform.IdentityRoute WHERE IdentityProviderSubject = @s", ("@s", subject));
        await RefusedAsync("no route");
        await Db.ExecAsync(Sql.AdminConnectionString, "INSERT platform.IdentityRoute (IdentityProviderSubject, TenantId, UserId) VALUES (@s, @t, @u)",
            ("@s", subject), ("@t", t), ("@u", userId));

        // An operator's account.
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 1 WHERE Id = @a", ("@a", accountId));
        var operatorBefore = await AccountStateAsync(accountId);
        Assert.Equal(TwoFactorResetOutcome.AccountRefused, await ResetAsync(t, userId));
        Assert.Equal(operatorBefore, await AccountStateAsync(accountId));
        await Db.ExecAsync(Sql.AdminConnectionString, "UPDATE [identity].Account SET IsPlatformOperator = 0 WHERE Id = @a", ("@a", accountId));

        // A link to an account that does not exist (the route follows the link through the trigger).
        await using (var connection = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(connection, "UPDATE platform.[User] SET IdentityProviderSubject = @s WHERE Id = @u", ("@s", Guid.NewGuid().ToString("D")), ("@u", userId));
        await RefusedAsync("no such account");
        await using (var connection = await Db.OpenAsync(Sql.AdminConnectionString, t))
            await Db.ExecAsync(connection, "UPDATE platform.[User] SET IdentityProviderSubject = @s WHERE Id = @u", ("@s", subject), ("@u", userId));

        // Repaired, it resets.
        Assert.Equal(TwoFactorResetOutcome.Reset, await ResetAsync(t, userId));
        Assert.NotEqual(before, await AccountStateAsync(accountId));
    }

    [Fact]
    public async Task The_reset_rolls_back_with_the_callers_transaction()
    {
        var t = await TenantAsync();
        var (userId, accountId) = await JoinedAsync(t);
        var before = await AccountStateAsync(accountId);

        await using (var db = TenantScope.Create(Sql, t))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.Equal(TwoFactorResetOutcome.Reset, await db.ResetAsync(userId, default));
            await tx.RollbackAsync();
        }
        Assert.Equal(before, await AccountStateAsync(accountId));
    }

    [Fact]
    public async Task Without_a_dealership_in_the_session_context_it_refuses_to_run()
    {
        var t = await TenantAsync();
        var (userId, accountId) = await JoinedAsync(t);
        var before = await AccountStateAsync(accountId);

        await using var connection = await Db.OpenAsync(Sql.AppConnectionString);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(connection,
            "DECLARE @o int; EXEC [identity].usp_ResetTwoFactor @UserId = @u, @Outcome = @o OUTPUT;", ("@u", userId)));
        Assert.Equal(50152, e.Number);
        Assert.Equal(before, await AccountStateAsync(accountId));
    }
}
