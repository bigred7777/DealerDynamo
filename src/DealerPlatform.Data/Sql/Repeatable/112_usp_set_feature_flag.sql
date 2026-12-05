-- Turns a module (Crm, Websites, Dms) on or off for the tenant in SESSION_CONTEXT, creating its FeatureFlag row if missing, and
-- writes an 'Ops:SetFeatureFlag' AuditLog row (module, before/after, plus the operator's account id from
-- SESSION_CONTEXT(N'OperatorSubject') and the IP from SESSION_CONTEXT(N'IpAddress') when the caller set them), in one transaction.
-- The console invalidates the tenant settings cache afterwards (Modules in the snapshot are the enabled flags).
-- Privileged: EXECUTE for dp_platform only (the operator console), never listed in security.ProcAccess.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 tenant not found; 50065 unknown module.
CREATE OR ALTER PROCEDURE platform.usp_SetFeatureFlag
    @Module  NVARCHAR(32),
    @Enabled BIT
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'platform.usp_SetFeatureFlag: no TenantId in SESSION_CONTEXT.', 1;
    IF @Module IS NULL OR @Module NOT IN (N'Crm', N'Websites', N'Dms') OR @Enabled IS NULL
        THROW 50065, N'platform.usp_SetFeatureFlag: unknown module.', 1;
    IF NOT EXISTS (SELECT 1 FROM platform.Tenant WHERE Id = @TenantId)
        THROW 50041, N'platform.usp_SetFeatureFlag: tenant not found.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Operator NVARCHAR(200) = TRY_CONVERT(NVARCHAR(200), SESSION_CONTEXT(N'OperatorSubject'));
    DECLARE @Ip NVARCHAR(45) = TRY_CONVERT(NVARCHAR(45), SESSION_CONTEXT(N'IpAddress'));
    DECLARE @FlagId UNIQUEIDENTIFIER, @Before BIT;

    BEGIN TRANSACTION;

    SELECT @FlagId = Id, @Before = IsEnabled
    FROM platform.FeatureFlag WITH (UPDLOCK, HOLDLOCK)
    WHERE TenantId = @TenantId AND Module = @Module;

    IF @FlagId IS NULL
    BEGIN
        SET @FlagId = NEWID();
        INSERT platform.FeatureFlag (Id, TenantId, Module, IsEnabled, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
        VALUES (@FlagId, @TenantId, @Module, @Enabled, @Now, @Now, @UserId, @UserId);
    END
    ELSE
        UPDATE platform.FeatureFlag
        SET IsEnabled = @Enabled, UpdatedAt = @Now, UpdatedBy = @UserId
        WHERE TenantId = @TenantId AND Id = @FlagId;

    INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @TenantId, N'FeatureFlag', @FlagId, N'Ops:SetFeatureFlag',
            CASE WHEN @Before IS NULL THEN NULL
                 ELSE (SELECT @Module AS Module, CAST(@Before AS BIT) AS IsEnabled FOR JSON PATH, WITHOUT_ARRAY_WRAPPER) END,
            (SELECT @Module AS Module, @Enabled AS IsEnabled, @Operator AS [Operator] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            @UserId, @Ip, @Now, @Now, @Now, @UserId, @UserId);

    COMMIT TRANSACTION;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_SetFeatureFlag TO dp_platform;
