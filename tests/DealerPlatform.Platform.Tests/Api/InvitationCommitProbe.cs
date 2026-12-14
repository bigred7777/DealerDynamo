using System.Security.Cryptography;
using DealerPlatform.Identity;
using DealerPlatform.Testing;
using Microsoft.AspNetCore.WebUtilities;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>
/// User management Task 3 (from the Task 2 review): an <see cref="IAccountEmailSender"/> that, when an invitation email is handed to it, looks on
/// a separate admin connection at what is already COMMITTED: the invitation row of the link's token and the People or staff audit actions of
/// its person. Reads use <c>READPAST</c>, so rows of a transaction still open are skipped rather than waited for: an email sent before its
/// transaction commits is seen with no invitation row (and without its audit row) instead of hanging the test. Then hands the email on.
/// </summary>
public sealed class InvitationCommitProbe(SqlServerFixture sql, IAccountEmailSender inner) : IAccountEmailSender
{
    /// <summary>What was committed when an invitation email was sent: whether its invitation row was, and the audit actions of its person.</summary>
    public sealed record Observation(string To, bool InvitationCommitted, IReadOnlyList<string> CommittedActions);

    private readonly List<Observation> _seen = [];
    private readonly Lock _lock = new();

    public IReadOnlyList<Observation> Seen
    {
        get
        {
            lock (_lock)
                return [.. _seen];
        }
    }

    public async Task SendAsync(AccountEmail email, CancellationToken ct)
    {
        if (email.Kind == AccountEmailKind.Invite)
        {
            var observation = await ObserveAsync(email);
            lock (_lock)
                _seen.Add(observation);
        }
        await inner.SendAsync(email, ct);
    }

    private async Task<Observation> ObserveAsync(AccountEmail email)
    {
        var token = QueryHelpers.ParseQuery(new Uri(email.Link!).Query)["token"].ToString();
        var hash = SHA256.HashData(Base64UrlDecode(token));
        List<object?[]> invite;
        await using (var conn = await Db.OpenAsync(sql.AdminConnectionString))
        {
            await Db.ExecAsync(conn, "SET LOCK_TIMEOUT 5000");
            invite = await Db.QueryAsync(conn, "SELECT TenantId, UserId FROM [identity].Invite WITH (READPAST) WHERE TokenHash = @h", ("@h", hash));
        }
        if (invite.Count == 0)
            return new Observation(email.To, false, []);

        var (tenantId, userId) = ((Guid)invite[0][0]!, (Guid)invite[0][1]!);
        await using var bound = await Db.OpenAsync(sql.AdminConnectionString, tenantId);
        await Db.ExecAsync(bound, "SET LOCK_TIMEOUT 5000");
        var actions = await Db.QueryAsync(bound,
            "SELECT Action FROM platform.AuditLog WITH (READPAST) WHERE TenantId = @t AND EntityId = @u AND (Action LIKE N'People:%' OR Action LIKE N'Ops:%') ORDER BY At, CreatedAt",
            ("@t", tenantId), ("@u", userId));
        return new Observation(email.To, true, [.. actions.Select(r => (string)r[0]!)]);
    }

    private static byte[] Base64UrlDecode(string text) => WebEncoders.Base64UrlDecode(text);
}
