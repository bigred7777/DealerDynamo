using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DealerPlatform.Data.Migrations
{
    /// <summary>
    /// Plan 7 Task 1: <c>DELETE /api/settings/{key}?rooftopId=</c> lets a dealer clear a store's own setting value on the app login (dp_app), so
    /// the manifest row of <c>platform.TenantSetting</c> becomes <c>ReadWriteDelete</c> (it was <c>ReadWrite</c>) and <c>usp_ApplyGrants</c>
    /// grants dp_app DELETE. Row-level security (the BEFORE DELETE block and the filter predicate) binds every delete to the tenant in
    /// SESSION_CONTEXT, and <c>SettingsService.ClearAsync</c> stays the only code that deletes a setting (it refuses a key the caller's tier may
    /// not change before it reads anything). The inline dp_platform DELETE grant of <c>PlatformTenantSettingClear</c> stays (redundant now that
    /// dp_app holds DELETE, since dp_platform is a member of dp_app; an applied migration is never edited). No schema change. Down sets the row
    /// back to <c>ReadWrite</c> and re-applies grants, which revokes dp_app's DELETE.
    /// </summary>
    public partial class PlatformTenantSettingDealerClear : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE security.TableAccess SET AppAccess = N'ReadWriteDelete' WHERE SchemaName = N'platform' AND TableName = N'TenantSetting';");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("UPDATE security.TableAccess SET AppAccess = N'ReadWrite' WHERE SchemaName = N'platform' AND TableName = N'TenantSetting';");
            migrationBuilder.Sql("EXEC security.usp_ApplyGrants;");
        }
    }
}
