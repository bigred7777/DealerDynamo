using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using DealerPlatform.Data;
using DealerPlatform.Security.People;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Identity;

/// <summary>
/// Turns an invite into an account. Each attempt:
/// <list type="number">
/// <item>finds the invite by the SHA-256 of the token on the dp_identity connection (<see cref="AccountsDbContext"/>), without a lock;</item>
/// <item>reads the invited person through the people directory on a context of the invite's dealership (<paramref name="dealerships"/>, the
/// app login: dp_identity cannot read <c>platform.User</c>) and the fingerprint of their address (<see cref="PeopleFingerprints.TryOfAsync"/>:
/// never creates a key; null only when the dealership has no fingerprint key, which after rollout step (c) can only end in 50046, an
/// invalid invitation). Both happen before the transaction opens, so the identity transaction never
/// waits on a People write from application code (a People write holds the person and then waits on the invite);</item>
/// <item>then, in one transaction: the invite again <c>WITH (UPDLOCK)</c>, the <see cref="IdentityAccount"/> with the person's address
/// (confirmed: following the emailed link proves it), and <c>platform.usp_AcceptInviteLinkV2</c> given the fingerprint, which links it. If
/// linking fails the account is rolled back.</item>
/// </list>
/// A person who is missing or whose stored values do not decrypt (or whose dealership's fingerprint key does not unwrap) answers
/// <see cref="InviteAcceptanceStatus.InvalidInvite"/> and creates nothing. A deadlock runs it once more from the start (<see cref="Attempts"/>).
/// An unreachable key-encryption key propagates (the API answers 503; the invite stays usable). Logs carry ids only.
/// </summary>
public sealed partial class InviteService(
    AccountsDbContext db, UserManager<IdentityAccount> users, TimeProvider time, Func<Guid, PlatformDbContext> dealerships, PeopleDirectory people,
    PeopleFingerprints fingerprints, ILogger<InviteService> log)
{
    private const int InvalidInviteError = 50046;

    /// <summary>SQL Server chose the transaction as a deadlock victim.</summary>
    private const int DeadlockError = 1205;

    /// <summary>
    /// How many times the acceptance runs when SQL Server picks it as a deadlock victim (a People change of the same person at the same moment
    /// takes its locks in the other order). Each attempt starts from the beginning in a new transaction on a fresh connection (the account the
    /// lost attempt created was rolled back with it); a second deadlock answers <see cref="InviteAcceptanceStatus.InvalidInvite"/>, never 500.
    /// </summary>
    internal const int Attempts = 2;

    public async Task<InviteAcceptance> AcceptAsync(string rawTokenBase64Url, string password, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(password);
        if (!TryHash(rawTokenBase64Url, out var hash))
            return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await AcceptOnceAsync(hash, password, ct);
            }
            catch (Exception e) when (IsDeadlock(e))
            {
                // Rolled back by SQL Server. The connection was closed (it may hold the invite's tenant pinned in SESSION_CONTEXT); the pool
                // resets it before the next attempt opens it again.
                db.ChangeTracker.Clear();
                if (attempt >= Attempts)
                    return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);
            }
        }
    }

    /// <summary>A deadlock victim (1205) anywhere in the chain: under an EF Core save the execution strategy wraps it twice.</summary>
    private static bool IsDeadlock(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is SqlException { Number: DeadlockError })
                return true;
        return false;
    }

    private async Task<InviteAcceptance> AcceptOnceAsync(byte[] hash, string password, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            // The invite without a lock, then the person and the fingerprint, all before the transaction.
            var found = await db.Invites.AsNoTracking().Where(i => i.TokenHash == hash)
                .Select(i => new { i.Id, i.TenantId, i.UserId, i.UsedAt, i.ExpiresAt }).SingleOrDefaultAsync(ct);
            if (found is null || found.UsedAt is not null || found.ExpiresAt <= now)
                return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);
            if (await InviteeAsync(found.Id, found.TenantId, found.UserId, ct) is not { } invitee)
                return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);

            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            // UPDLOCK: a concurrent accept of the same token waits here, then sees it used.
            var invite = await db.Invites.FromSql($"SELECT * FROM [identity].Invite WITH (UPDLOCK, ROWLOCK) WHERE TokenHash = {hash}")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (invite is null || invite.UsedAt is not null || invite.ExpiresAt <= now || invite.Id != found.Id)
                return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);

            var account = new IdentityAccount
            {
                UserName = invitee.Email,
                Email = invitee.Email,
                EmailConfirmed = true,
                CreatedAt = now,
            };
            var created = await users.CreateAsync(account, password);
            if (!created.Succeeded)
            {
                db.ChangeTracker.Clear();
                return InviteAcceptance.Failed(Classify(created.Errors), created.Errors);
            }

            // Pins the invite's tenant in SESSION_CONTEXT (read-only) on this connection. EF closes the connection when the
            // transaction ends, and SqlClient resets session context before the pooled connection is used again.
            // The procedure requires the invitation's and the person's fingerprint to be the account address's (people data encryption Task 7).
            var fingerprint = new SqlParameter("@EmailFingerprint", SqlDbType.Binary, PeopleFingerprints.Size) { Value = (object?)invitee.Fingerprint ?? DBNull.Value };
            await db.Database.ExecuteSqlRawAsync("EXEC platform.usp_AcceptInviteLinkV2 @InviteId = @InviteId, @AccountId = @AccountId, @EmailFingerprint = @EmailFingerprint",
                [new SqlParameter("@InviteId", invite.Id), new SqlParameter("@AccountId", account.Id), fingerprint], ct);
            await tx.CommitAsync(ct);
            return InviteAcceptance.Accepted(account.Id);
        }
        catch (SqlException e) when (e.Number == InvalidInviteError)
        {
            db.ChangeTracker.Clear();
            return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);
        }
        catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 })
        {
            // Lost a race for the address to another account creation.
            db.ChangeTracker.Clear();
            return InviteAcceptance.Failed(InviteAcceptanceStatus.EmailInUse, [new IdentityErrorDescriber().DuplicateEmail("")]);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed record Invitee(string Email, byte[]? Fingerprint);

    /// <summary>
    /// The invited person's address (through the people directory, on a context of their dealership) and its fingerprint, or null when the
    /// person is missing or cannot be read: their stored values do not decrypt, the dealership's fingerprint key does not unwrap, or the
    /// address has no fingerprint. Writes nothing.
    /// </summary>
    private async Task<Invitee?> InviteeAsync(Guid inviteId, Guid tenantId, Guid userId, CancellationToken ct)
    {
        try
        {
            Person? person;
            await using (var dealership = dealerships(tenantId))
                person = await people.PersonOfAsync(dealership, userId, ct);
            if (person is null || !person.Readable)
            {
                LogInviteeUnusable(log, inviteId, userId, tenantId, person is null ? "missing" : "unreadable");
                return null;
            }

            return new Invitee(person.Email, await fingerprints.TryOfAsync(tenantId, person.Email, ct));
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            LogInviteeUnusable(log, inviteId, userId, tenantId, e.GetType().Name);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invite {InviteId} of user {UserId} in tenant {TenantId} not accepted: the person cannot be used ({Reason})")]
    private static partial void LogInviteeUnusable(ILogger logger, Guid inviteId, Guid userId, Guid tenantId, string reason);

    /// <summary>
    /// Only password-policy failures are the invitee's to fix with another password. A duplicate address is <see cref="InviteAcceptanceStatus.EmailInUse"/>;
    /// anything else (an address the account rules refuse, e.g. too long) cannot succeed with this invite.
    /// </summary>
    private static InviteAcceptanceStatus Classify(IEnumerable<IdentityError> errors)
    {
        var codes = errors.Select(e => e.Code).ToList();
        if (codes.Any(c => c is "DuplicateEmail" or "DuplicateUserName"))
            return InviteAcceptanceStatus.EmailInUse;
        return codes.Count > 0 && codes.All(c => c.StartsWith("Password", StringComparison.Ordinal))
            ? InviteAcceptanceStatus.PasswordRejected
            : InviteAcceptanceStatus.InvalidInvite;
    }

    private static bool TryHash(string? token, out byte[] hash)
    {
        hash = [];
        if (string.IsNullOrEmpty(token) || token.Length != 43)
            return false;
        Span<byte> raw = stackalloc byte[32];
        if (Base64Url.DecodeFromChars(token, raw, out var consumed, out var written) != System.Buffers.OperationStatus.Done
            || consumed != token.Length || written != 32)
            return false;
        hash = SHA256.HashData(raw);
        CryptographicOperations.ZeroMemory(raw);
        return true;
    }
}
