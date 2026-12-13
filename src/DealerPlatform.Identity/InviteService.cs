using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Identity;

/// <summary>
/// Turns an invite into an account. Runs on the dp_identity connection (<see cref="AccountsDbContext"/>): finds the invite by the
/// SHA-256 of the token, creates the <see cref="IdentityAccount"/> (address from the invite, confirmed because following the
/// emailed link proves it), then links it with <c>platform.usp_AcceptInviteLink</c>, all in one transaction: if linking fails the
/// account is rolled back. A deadlock runs it once more from the start (<see cref="Attempts"/>).
/// </summary>
public sealed class InviteService(AccountsDbContext db, UserManager<IdentityAccount> users, TimeProvider time)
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

    private static bool IsDeadlock(Exception e) =>
        e is SqlException { Number: DeadlockError } || e.InnerException is SqlException { Number: DeadlockError };

    private async Task<InviteAcceptance> AcceptOnceAsync(byte[] hash, string password, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

            // UPDLOCK: a concurrent accept of the same token waits here, then sees it used.
            var invite = await db.Invites.FromSql($"SELECT * FROM [identity].Invite WITH (UPDLOCK, ROWLOCK) WHERE TokenHash = {hash}")
                .AsNoTracking().SingleOrDefaultAsync(ct);
            if (invite is null || invite.UsedAt is not null || invite.ExpiresAt <= now)
                return InviteAcceptance.Failed(InviteAcceptanceStatus.InvalidInvite);

            var account = new IdentityAccount
            {
                UserName = invite.Email,
                Email = invite.Email,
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
            await db.Database.ExecuteSqlAsync($"EXEC platform.usp_AcceptInviteLink @InviteId = {invite.Id}, @AccountId = {account.Id}", ct);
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
