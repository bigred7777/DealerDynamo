using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// User management Task 2: the dealer's People list shows when each invitation expires, but <c>identity.Invite</c> is ProcOnly and outside
    /// RLS for the app login. Repeatable <c>115_usp_list_invitations</c> creates <c>platform.usp_ListInvitations</c> (the tenant from
    /// SESSION_CONTEXT, only unused invitations, only the user id and expiry; ownership chaining, no EXECUTE AS), and this migration lists it in
    /// <c>security.ProcAccess</c> so <c>usp_ApplyGrants</c> grants dp_app EXECUTE. In a fresh build <c>identity.Invite</c> is created later
    /// by the Accounts migration (deferred name resolution, as for <c>platform.usp_AcceptInviteLink</c>). No schema change. Down removes the
    /// manifest row and the procedure and re-applies grants.
    /// </summary>
    public partial class PlatformListInvitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // usp_ApplyGrants rejects a ProcAccess row for a procedure that does not exist: create it first.
            foreach (var batch in SqlScripts.GetBatches("115_usp_list_invitations"))
                migrationBuilder.Sql(batch);
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'platform', N'usp_ListInvitations');");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'platform' AND ProcName = N'usp_ListInvitations';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_ListInvitations;");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
