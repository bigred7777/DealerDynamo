using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Staff console Task 12: <c>DELETE /ops/tenants/{id}/settings/{key}?rooftopId=</c> removes a store's own setting row on the operator login.
    /// One inline grant, <c>DELETE ON platform.TenantSetting</c> to dp_platform (the manifest row stays <c>ReadWrite</c>, so dp_app, the
    /// dealers' login, still cannot delete a setting; <c>usp_ApplyGrants</c> manages dp_app only and never touches this grant). No schema
    /// change. Down revokes it.
    /// </summary>
    public partial class PlatformTenantSettingClear : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("GRANT DELETE ON OBJECT::platform.TenantSetting TO dp_platform;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("REVOKE DELETE ON OBJECT::platform.TenantSetting FROM dp_platform;");
        }
    }
}
