-- Superseded by platform.usp_CreateTenantV2 (Repeatable/119) and refusing since people data encryption Task 7 (rollout step (c)): every
-- call fails with 50162 and changes nothing (no dealership, no person, no invitation). It stays because an applied migration executes this
-- script mid-chain (OperatorProcs); its parameters and its grant (EXECUTE for dp_platform only) stay as they were. The plan-to-module
-- mapping now lives only in 119.
-- Errors: 50162 superseded.
CREATE OR ALTER PROCEDURE platform.usp_CreateTenant
    @Name             NVARCHAR(100),
    @PlanCode         NVARCHAR(40),
    @RooftopName      NVARCHAR(100),
    @DealerCode       NVARCHAR(40),
    @TimeZone         NVARCHAR(100),
    @AdminEmail       NVARCHAR(320),
    @AdminDisplayName NVARCHAR(100),
    @TenantId         UNIQUEIDENTIFIER OUTPUT,
    @InviteToken      VARBINARY(32) OUTPUT,
    @AdminUserId      UNIQUEIDENTIFIER = NULL OUTPUT
AS
BEGIN
    SET NOCOUNT ON;
    SET @TenantId = NULL;
    SET @InviteToken = NULL;
    SET @AdminUserId = NULL;
    THROW 50162, N'platform.usp_CreateTenant is superseded by platform.usp_CreateTenantV2.', 1;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_CreateTenant TO dp_platform;
