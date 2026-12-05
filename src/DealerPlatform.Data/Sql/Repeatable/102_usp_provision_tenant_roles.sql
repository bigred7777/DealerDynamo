CREATE OR ALTER PROCEDURE platform.usp_ProvisionTenantRoles
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId uniqueidentifier = TRY_CONVERT(uniqueidentifier, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50001, 'usp_ProvisionTenantRoles requires SESSION_CONTEXT TenantId.', 1;
    DECLARE @UserId uniqueidentifier = TRY_CONVERT(uniqueidentifier, SESSION_CONTEXT(N'UserId'));
    DECLARE @Now datetime2(3) = SYSUTCDATETIME();

    BEGIN TRANSACTION;

    INSERT platform.Role (Id, TenantId, Name, TemplateCode, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @TenantId, t.Name, t.Code, @Now, @Now, @UserId, @UserId
    FROM platform.RoleTemplate t
    WHERE NOT EXISTS (SELECT 1 FROM platform.Role r WHERE r.TenantId = @TenantId AND r.TemplateCode = t.Code);

    INSERT platform.RolePermission (Id, TenantId, RoleId, PermissionId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @TenantId, r.Id, rtp.PermissionId, @Now, @Now, @UserId, @UserId
    FROM platform.Role r
    JOIN platform.RoleTemplate t ON t.Code = r.TemplateCode
    JOIN platform.RoleTemplatePermission rtp ON rtp.RoleTemplateId = t.Id
    WHERE r.TenantId = @TenantId
      AND NOT EXISTS (SELECT 1 FROM platform.RolePermission rp
                      WHERE rp.TenantId = @TenantId AND rp.RoleId = r.Id AND rp.PermissionId = rtp.PermissionId);

    COMMIT TRANSACTION;
END
