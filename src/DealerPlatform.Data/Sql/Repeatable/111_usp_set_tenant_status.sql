-- Sets the status of the tenant in SESSION_CONTEXT (Trial, Active, Suspended, Closed) and writes an 'Ops:SetTenantStatus'
-- AuditLog row (before/after status, plus the operator's account id from SESSION_CONTEXT(N'OperatorSubject') and the IP from
-- SESSION_CONTEXT(N'IpAddress') when the caller set them), in one transaction. Suspended/Closed tenants are refused by the API's
-- tenant resolution (the console invalidates the tenant settings cache afterwards; the cache TTLs bound staleness at 60 s anyway).
-- Privileged: EXECUTE for dp_platform only (the operator console), never listed in security.ProcAccess.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 tenant not found; 50064 not a tenant status.
CREATE OR ALTER PROCEDURE platform.usp_SetTenantStatus
    @Status NVARCHAR(32)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'platform.usp_SetTenantStatus: no TenantId in SESSION_CONTEXT.', 1;
    IF @Status IS NULL OR @Status NOT IN (N'Trial', N'Active', N'Suspended', N'Closed')
        THROW 50064, N'platform.usp_SetTenantStatus: not a tenant status.', 1;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Operator NVARCHAR(200) = TRY_CONVERT(NVARCHAR(200), SESSION_CONTEXT(N'OperatorSubject'));
    DECLARE @Ip NVARCHAR(45) = TRY_CONVERT(NVARCHAR(45), SESSION_CONTEXT(N'IpAddress'));
    DECLARE @Before NVARCHAR(32);

    BEGIN TRANSACTION;

    SELECT @Before = Status FROM platform.Tenant WITH (UPDLOCK, HOLDLOCK) WHERE Id = @TenantId;
    IF @Before IS NULL
        THROW 50041, N'platform.usp_SetTenantStatus: tenant not found.', 1;

    UPDATE platform.Tenant
    SET Status = @Status, UpdatedAt = @Now, UpdatedBy = @UserId
    WHERE Id = @TenantId;

    INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @TenantId, N'Tenant', @TenantId, N'Ops:SetTenantStatus',
            (SELECT @Before AS Status FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            (SELECT @Status AS Status, @Operator AS [Operator] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            @UserId, @Ip, @Now, @Now, @Now, @UserId, @UserId);

    COMMIT TRANSACTION;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_SetTenantStatus TO dp_platform;
