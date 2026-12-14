using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// People data encryption Task 1, rollout step (a): <c>identity.Invite</c> gains the nullable <c>EmailFingerprint</c> (binary(32)).
    /// Repeatables <c>117_usp_create_invite_v2</c> (<c>identity.usp_CreateInviteV2</c>, listed in security.ProcAccess so dp_app gets EXECUTE,
    /// plus its inline grant to dp_platform) and <c>118_usp_accept_invite_link_v2</c> (<c>platform.usp_AcceptInviteLinkV2</c>, EXECUTE for
    /// dp_identity beside it). An Accounts migration because both name <c>identity.Invite.EmailFingerprint</c>, and 117 lives in schema
    /// identity; it runs after the platform chain, so <c>platform.User.EmailFingerprint</c> (PeopleEncryptedColumns) exists. Nothing calls the
    /// procedures yet. Down removes the manifest row, both procedures and the column, and re-applies grants.
    /// </summary>
    public partial class IdentityInviteFingerprint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "identity",
                table: "Invite",
                type: "binary(32)",
                nullable: true);

            // usp_ApplyGrants rejects a ProcAccess row for a procedure that does not exist: create it first.
            foreach (var script in new[] { "117_usp_create_invite_v2", "118_usp_accept_invite_link_v2" })
                foreach (var batch in SqlScripts.GetBatches(script))
                    migrationBuilder.Sql(batch);
            migrationBuilder.Sql("INSERT security.ProcAccess (SchemaName, ProcName) VALUES (N'identity', N'usp_CreateInviteV2');");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE security.ProcAccess WHERE SchemaName = N'identity' AND ProcName = N'usp_CreateInviteV2';");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS platform.usp_AcceptInviteLinkV2;");
            migrationBuilder.Sql("DROP PROCEDURE IF EXISTS [identity].usp_CreateInviteV2;");

            migrationBuilder.DropColumn(
                name: "EmailFingerprint",
                schema: "identity",
                table: "Invite");

            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
