using DealerPlatform.Data.Platform;
using DealerPlatform.Data.Tests.Infrastructure;
using DealerPlatform.Testing;
using Microsoft.Data.SqlClient;

namespace DealerPlatform.Data.Tests.Tenancy;

/// <summary>
/// User management Task 2: <c>platform.usp_ListInvitations</c> (Repeatable/115, migration PlatformListInvitations) lets the app login learn
/// when its own users' open invitations expire, although <c>identity.Invite</c> is ProcOnly and outside RLS for it. Only the caller's tenant
/// (from SESSION_CONTEXT), only unused invitations, and only the user and expiry: never the token hash or the address.
/// </summary>
[Collection("sql")]
public class InvitationListTests(SqlServerFixture sql)
{
    private static string Unique() => Guid.NewGuid().ToString("N")[..12];

    private async Task<Guid> InvitedUserAsync(Guid tenantId)
    {
        var user = new User { TenantId = tenantId, Email = $"p{Unique()}@example.com", DisplayName = "Pat Example", Status = UserStatus.Invited };
        await using var db = TenantScope.Create(sql, tenantId);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    private async Task InviteAsync(Guid tenantId, Guid userId)
    {
        await using var app = await Db.OpenAsync(sql.AppConnectionString, tenantId);
        await Db.ExecAsync(app, "DECLARE @raw VARBINARY(32); EXEC [identity].usp_CreateInvite @UserId = @u, @RawToken = @raw OUTPUT;", ("@u", userId));
    }

    private static async Task<(List<string> Columns, List<(Guid UserId, DateTime ExpiresAt)> Rows)> ListAsync(
        string connectionString, Guid tenantId, Guid? userId = null)
    {
        await using var conn = await Db.OpenAsync(connectionString, tenantId);
        await using var command = new SqlCommand("platform.usp_ListInvitations", conn) { CommandType = System.Data.CommandType.StoredProcedure };
        if (userId is { } u)
            command.Parameters.AddWithValue("@UserId", u);
        await using var reader = await command.ExecuteReaderAsync();
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<(Guid, DateTime)>();
        while (await reader.ReadAsync())
            rows.Add((reader.GetGuid(0), reader.GetDateTime(1)));
        return (columns, rows);
    }

    [Fact]
    public async Task App_login_lists_its_own_open_invitations_and_nothing_else()
    {
        var (a, _) = await TestData.SeedTenantAsync(sql, "Invites A " + Unique());
        var (b, _) = await TestData.SeedTenantAsync(sql, "Invites B " + Unique());
        var first = await InvitedUserAsync(a);
        var second = await InvitedUserAsync(a);
        var used = await InvitedUserAsync(a);
        var other = await InvitedUserAsync(b);
        foreach (var user in new[] { first, second, used })
            await InviteAsync(a, user);
        await InviteAsync(a, first); // a second link replaces the first: still one row
        await InviteAsync(b, other);
        await Db.ExecAsync(sql.AdminConnectionString, "UPDATE [identity].Invite SET UsedAt = SYSUTCDATETIME() WHERE UserId = @u", ("@u", used));

        var before = DateTime.UtcNow;
        var (columns, rows) = await ListAsync(sql.AppConnectionString, a);
        Assert.Equal(["UserId", "ExpiresAt"], columns);
        Assert.Equal(new[] { first, second }.Order(), rows.Select(r => r.UserId).Order());
        Assert.All(rows, r => Assert.InRange(r.ExpiresAt, before.AddDays(7).AddMinutes(-5), before.AddDays(7).AddMinutes(5)));

        // One user only; another tenant's user is not found from this tenant.
        Assert.Equal([second], (await ListAsync(sql.AppConnectionString, a, second)).Rows.Select(r => r.UserId));
        Assert.Empty((await ListAsync(sql.AppConnectionString, a, other)).Rows);
        Assert.Equal([other], (await ListAsync(sql.AppConnectionString, b)).Rows.Select(r => r.UserId));
        // The staff login (a dp_app member) reaches it too, bound to the pinned tenant.
        Assert.Equal(2, (await ListAsync(sql.PlatformConnectionString, a)).Rows.Count);
    }

    [Fact]
    public async Task Without_a_tenant_it_refuses()
    {
        await using var conn = await Db.OpenAsync(sql.AppConnectionString);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ExecAsync(conn, "EXEC platform.usp_ListInvitations"));
        Assert.Equal(50150, e.Number);
    }

    [Fact]
    public async Task App_login_may_execute_it_through_the_manifest_and_still_not_read_the_table()
    {
        Assert.Equal(1, await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM security.ProcAccess WHERE SchemaName = N'platform' AND ProcName = N'usp_ListInvitations'"));
        Assert.Equal(1, await Db.ScalarAsync(sql.AdminConnectionString, """
            SELECT COUNT(*) FROM sys.database_permissions
            WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(N'dp_app') AND class = 1
              AND major_id = OBJECT_ID(N'platform.usp_ListInvitations') AND permission_name = N'EXECUTE' AND state = N'G'
            """));
        // Not EXECUTE AS: no module of this procedure runs as another principal.
        Assert.Equal(0, await Db.ScalarAsync(sql.AdminConnectionString,
            "SELECT COUNT(*) FROM sys.sql_modules WHERE object_id = OBJECT_ID(N'platform.usp_ListInvitations') AND execute_as_principal_id IS NOT NULL"));
        var (t, _) = await TestData.SeedTenantAsync(sql, "Invites C " + Unique());
        await using var app = await Db.OpenAsync(sql.AppConnectionString, t);
        var e = await Assert.ThrowsAsync<SqlException>(() => Db.ScalarAsync(app, "SELECT COUNT(*) FROM [identity].Invite"));
        Assert.True(Db.IsPermissionDenied(e), $"{e.Number}: {e.Message}");
    }
}
