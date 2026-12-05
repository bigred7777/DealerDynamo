using Microsoft.Data.SqlClient;

namespace DealerPlatform.Data.Tests.Infrastructure;

/// <summary>
/// Ruling R14: claims that route pre-tenant traffic (verified hostnames, identity subjects, inbound addresses) are written only by
/// privileged procedures that dp_platform may execute and dp_app may not. These helpers call them on the platform login, with the
/// tenant in SESSION_CONTEXT, as the operator console / onboarding service will.
/// </summary>
public static class Routing
{
    public static async Task VerifySiteDomainAsync(SqlServerFixture f, Guid tenantId, Guid siteDomainId)
    {
        await using var conn = await Db.OpenAsync(f.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC web.usp_VerifySiteDomain @SiteDomainId = @d", ("@d", siteDomainId));
    }

    public static async Task LinkIdentityAsync(SqlServerFixture f, Guid tenantId, Guid userId, string? subject)
    {
        await using var conn = await Db.OpenAsync(f.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC platform.usp_LinkIdentity @UserId = @u, @Subject = @s", ("@u", userId), ("@s", (object?)subject ?? DBNull.Value));
    }

    public static async Task<Guid> AssignInboundAddressAsync(
        SqlServerFixture f, Guid tenantId, Guid rooftopId, string kind, string address, string purpose = "SalesLeads")
    {
        await using var conn = await Db.OpenAsync(f.PlatformConnectionString, tenantId);
        await using var cmd = new SqlCommand(
            "EXEC integration.usp_AssignInboundAddress @RooftopId = @r, @Kind = @k, @Address = @a, @Purpose = @p, @InboundAddressId = @id OUTPUT", conn);
        cmd.Parameters.AddWithValue("@r", rooftopId);
        cmd.Parameters.AddWithValue("@k", kind);
        cmd.Parameters.AddWithValue("@a", address);
        cmd.Parameters.AddWithValue("@p", purpose);
        var id = cmd.Parameters.Add("@id", System.Data.SqlDbType.UniqueIdentifier);
        id.Direction = System.Data.ParameterDirection.Output;
        await cmd.ExecuteNonQueryAsync();
        return (Guid)id.Value;
    }

    public static async Task RetireInboundAddressAsync(SqlServerFixture f, Guid tenantId, Guid inboundAddressId)
    {
        await using var conn = await Db.OpenAsync(f.PlatformConnectionString, tenantId);
        await Db.ExecAsync(conn, "EXEC integration.usp_RetireInboundAddress @InboundAddressId = @i", ("@i", inboundAddressId));
    }
}
