using DealerPlatform.Data.Sql;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Identity.Migrations
{
    /// <summary>
    /// People data encryption Task 7, rollout step (c): every invitation carries its person's address fingerprint. First
    /// <c>012_invite_fingerprint_fill</c> (per dealership: the person's fingerprint into each invitation without one, where it still belongs
    /// to that person; invitations that could never be accepted are deleted). Then <c>identity.Invite.EmailFingerprint</c> becomes NOT NULL
    /// (no default: the scaffolded defaultValue was removed by hand, it would have filled NULLs with zeros) and the plain <c>Email</c> gets the
    /// default <c>N''</c> (<c>identity.usp_CreateInviteV2</c> no longer writes it). The scaffolded DropColumn of <c>Email</c> was removed by
    /// hand: Task 8 drops it. Runs after the platform chain, so <c>PeopleEncryptedRequired</c> has already made every person's fingerprint
    /// required. Down restores the nullable column and removes the default (deleted invitations are not restored).
    /// </summary>
    public partial class IdentityInviteFingerprintRequired : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            foreach (var batch in SqlScripts.GetBatches("012_invite_fingerprint_fill"))
                migrationBuilder.Sql(batch);

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "identity",
                table: "Invite",
                type: "binary(32)",
                nullable: false,
                oldClrType: typeof(byte[]),
                oldType: "binary(32)",
                oldNullable: true);

            migrationBuilder.Sql("ALTER TABLE [identity].Invite ADD CONSTRAINT DF_Invite_Email DEFAULT N'' FOR Email;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE [identity].Invite DROP CONSTRAINT DF_Invite_Email;");

            migrationBuilder.AlterColumn<byte[]>(
                name: "EmailFingerprint",
                schema: "identity",
                table: "Invite",
                type: "binary(32)",
                nullable: true,
                oldClrType: typeof(byte[]),
                oldType: "binary(32)");
        }
    }
}
