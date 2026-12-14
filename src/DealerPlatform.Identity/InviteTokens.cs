using System.Buffers.Text;
using System.Data;
using DealerPlatform.Data;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace DealerPlatform.Identity;

public static class InviteTokens
{
    /// <summary>
    /// Creates an invite for a user of the current tenant through <c>identity.usp_CreateInviteV2</c> (dp_app/dp_platform, tenant
    /// context required; it copies the person's address and, once the person is converted, the address's fingerprint into the invite) and returns the raw token, base64url-encoded, for the invite link. It is returned once and never stored
    /// (the table keeps its SHA-256). Creating an invite revokes the user's earlier unused invites. Throws <see cref="SqlException"/>
    /// 50040 (no tenant context), 50041 (no such user in this tenant), 50045 (user is not awaiting an invite).
    /// </summary>
    public static async Task<string> CreateInviteAsync(this PlatformDbContext db, Guid userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var token = new SqlParameter("@RawToken", SqlDbType.VarBinary, 32) { Direction = ParameterDirection.Output };
        await db.Database.ExecuteSqlRawAsync("EXEC [identity].usp_CreateInviteV2 @UserId = @UserId, @RawToken = @RawToken OUTPUT",
            [new SqlParameter("@UserId", userId), token], ct);
        return Base64Url.EncodeToString((byte[])token.Value);
    }
}
