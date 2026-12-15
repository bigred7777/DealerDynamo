using DealerPlatform.Api.Auth;
using DealerPlatform.Data.Platform;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 2: <see cref="InvitationSender"/>, the one place invitation emails are sent from (the staff console's first
/// administrator and <c>resendInvite</c>, and the People endpoints of Task 3). Two steps: <see cref="InvitationSender.PrepareAsync"/> creates the
/// invitation inside the caller's transaction, <see cref="InvitationSender.SendAsync"/> emails it after the caller commits and answers sent or
/// email-failed. Neither logs the address or the link. Fake senders only; no real waits.
/// </summary>
[Collection("platform")]
public sealed class InvitationSenderTests(PlatformFixture platform)
{
    private const string InviteUrl = "https://app.dealer.example/account/accept-invite";

    private SqlServerFixture Sql => platform.Sql;

    private sealed class FakeSender : IAccountEmailSender
    {
        public List<AccountEmail> Sent { get; } = [];
        public Exception? Fail { get; init; }

        public Task SendAsync(AccountEmail email, CancellationToken ct)
        {
            Assert.False(ct.CanBeCanceled); // sent after commit: the caller going away must not stop it
            if (Fail is not null)
                throw Fail;
            Sent.Add(email);
            return Task.CompletedTask;
        }
    }

    private (InvitationSender Sender, CapturingLoggerProvider Logs) Create(IAccountEmailSender emails)
    {
        var logs = new CapturingLoggerProvider();
        var loggers = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        return (new InvitationSender(emails, Options.Create(new AccountLinkOptions { InviteUrl = InviteUrl }), TestPeople.Directory(Sql),
            loggers.CreateLogger<InvitationSender>()), logs);
    }

    private static string LogText(CapturingLoggerProvider logs) => string.Join("\n", logs.Entries.Select(e => e.AllText));

    private async Task<(Guid TenantId, Guid UserId, string Email)> InvitedUserAsync()
    {
        var (tenantId, _) = await TestData.SeedTenantAsync(Sql, "Invitations " + Guid.NewGuid().ToString("N")[..10]);
        var email = $"ivy.{Guid.NewGuid():N}@example.com";
        var (userId, _) = await TestSignIn.CreateInvitedUserAsync(Sql, tenantId, email, "Ivy Example");
        return (tenantId, userId, email);
    }

    private async Task<int> OpenInvitesAsync(Guid tenantId, Guid userId) => Convert.ToInt32(await Db.ScalarAsync(Sql.AdminConnectionString,
        "SELECT COUNT(*) FROM [identity].Invite WHERE TenantId = @t AND UserId = @u AND UsedAt IS NULL", ("@t", tenantId), ("@u", userId)));

    [Fact]
    public async Task Prepare_then_send_emails_a_link_that_carries_the_new_token()
    {
        var (tenantId, userId, email) = await InvitedUserAsync();
        var emails = new FakeSender();
        var (sender, logs) = Create(emails);

        PreparedInvitation prepared;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            prepared = Assert.IsType<PreparedInvitation>(await sender.PrepareAsync(db, userId, CancellationToken.None));
            // Nothing is sent while the caller's transaction is open.
            Assert.Empty(emails.Sent);
            await tx.CommitAsync();
        }
        Assert.Equal((tenantId, userId), (prepared.TenantId, prepared.UserId));
        Assert.Equal(1, await OpenInvitesAsync(tenantId, userId));

        Assert.Equal(InvitationOutcome.Sent, await sender.SendAsync(prepared));
        var sent = Assert.Single(emails.Sent);
        Assert.Equal((AccountEmailKind.Invite, email), (sent.Kind, sent.To));
        Assert.StartsWith(InviteUrl + "?token=", sent.Link, StringComparison.Ordinal);
        var token = QueryHelpers.ParseQuery(new Uri(sent.Link!).Query)["token"].ToString();
        Assert.Equal(43, token.Length); // 32 bytes, base64url without padding

        // The prepared invitation never prints its address or token.
        Assert.DoesNotContain(email, prepared.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token, prepared.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(email, LogText(logs), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token, LogText(logs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rolled_back_preparation_leaves_no_invitation()
    {
        var (tenantId, userId, _) = await InvitedUserAsync();
        var (sender, _) = Create(new FakeSender());
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            Assert.NotNull(await sender.PrepareAsync(db, userId, CancellationToken.None));
            await tx.RollbackAsync();
        }
        Assert.Equal(0, await OpenInvitesAsync(tenantId, userId));
    }

    [Fact]
    public async Task Prepare_answers_null_for_a_user_of_another_dealership_and_refuses_an_accepted_one()
    {
        var (tenantId, userId, _) = await InvitedUserAsync();
        var (otherTenant, _) = await TestData.SeedTenantAsync(Sql, "Invitations other " + Guid.NewGuid().ToString("N")[..10]);
        var (sender, _) = Create(new FakeSender());

        await using (var other = TenantScope.Create(Sql, otherTenant))
        {
            Assert.Null(await sender.PrepareAsync(other, userId, CancellationToken.None));
            Assert.Null(await sender.PrepareAsync(other, Guid.NewGuid(), CancellationToken.None));
        }
        Assert.Equal(0, await OpenInvitesAsync(tenantId, userId));

        // A person who is not awaiting an invitation: the procedure's 50045 reaches the caller (which answers 409).
        await using var db = TenantScope.Create(Sql, tenantId);
        var user = await db.Set<User>().SingleAsync(u => u.Id == userId);
        user.Status = UserStatus.Active;
        await db.SaveChangesAsync();
        var e = await Assert.ThrowsAsync<SqlException>(() => sender.PrepareAsync(db, userId, CancellationToken.None));
        Assert.Equal(50045, e.Number);
    }

    [Fact]
    public async Task A_failed_send_answers_email_failed_and_logs_only_the_error_type()
    {
        var emails = new FakeSender { Fail = new InvalidOperationException("SMTP refused ivy.fail@example.com for FAKE-TOKEN-zz") };
        var (sender, logs) = Create(emails);
        var userId = Guid.NewGuid();
        var tenantId = Guid.NewGuid();
        var prepared = InvitationSender.Prepared(tenantId, userId, "ivy.fail@example.com", new byte[32]);

        Assert.Equal(InvitationOutcome.EmailFailed, await sender.SendAsync(prepared));
        var line = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal($"The invitation email of user {userId} in tenant {tenantId} was not sent (InvalidOperationException)", line.Message);
        Assert.Null(line.Exception); // the exception's message may name the recipient
        Assert.DoesNotContain("ivy.fail", LogText(logs), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FAKE-TOKEN", LogText(logs), StringComparison.Ordinal);
    }

    /// <summary>
    /// People data encryption, Task 4: a person whose stored address does not decrypt still gets the invitation (it stands), but nothing is
    /// sent to an empty or wrong address: the outcome is "not sent", logged with the ids and the kind only.
    /// </summary>
    [Fact]
    public async Task An_invitation_to_a_person_whose_address_does_not_decrypt_is_created_and_reported_not_sent()
    {
        var (tenantId, userId, email) = await InvitedUserAsync();
        await using (var admin = await Db.OpenAsync(Sql.AdminConnectionString, tenantId))
            await Db.ExecAsync(admin, "UPDATE platform.[User] SET EncryptionKeyId = N'dek-20261214000000-00000000' WHERE Id = @id", ("@id", userId));
        var emails = new FakeSender();
        var (sender, logs) = Create(emails);

        PreparedInvitation prepared;
        await using (var db = TenantScope.Create(Sql, tenantId))
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            prepared = Assert.IsType<PreparedInvitation>(await sender.PrepareAsync(db, userId, CancellationToken.None));
            await tx.CommitAsync();
        }
        Assert.Equal(1, await OpenInvitesAsync(tenantId, userId));

        Assert.Equal(InvitationOutcome.EmailFailed, await sender.SendAsync(prepared));
        Assert.Empty(emails.Sent);
        var line = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Equal($"The invitation email of user {userId} in tenant {tenantId} was not sent (PersonUnreadable)", line.Message);
        Assert.DoesNotContain(email, LogText(logs), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", LogText(logs), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_cancellation_from_the_sender_is_not_swallowed()
    {
        var (sender, _) = Create(new FakeSender { Fail = new OperationCanceledException() });
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sender.SendAsync(InvitationSender.Prepared(Guid.NewGuid(), Guid.NewGuid(), "ivy@example.com", new byte[32])));
    }
}
