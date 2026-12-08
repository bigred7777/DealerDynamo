-- Sets the status of the tenant in SESSION_CONTEXT (Trial, Active, Suspended, Closed) and writes an 'Ops:SetTenantStatus'
-- AuditLog row (before/after status, the reason, the trial end date, plus the operator's account id from
-- SESSION_CONTEXT(N'OperatorSubject') and the IP from SESSION_CONTEXT(N'IpAddress') when the caller set them), in one transaction.
-- @Reason (required, 1-500 characters, trimmed) says why. @TrialEndsAt (UTC) is stored only with Trial and cleared for every other
-- status. Closed is final: a Closed tenant cannot change status (not even to Closed again). Suspended/Closed tenants are refused by
-- the API's tenant resolution (the console invalidates the tenant settings cache afterwards; the cache TTLs bound staleness at 60 s
-- anyway); the send, lead and inbound gates read the status uncached (DealerPlatform.Crm.Tenancy.TenantAvailability).
-- Older schemas (Sql/README.md): migration OperatorProcs EXECs this script before platform.Tenant.TrialEndsAt exists (migration
-- PlatformTenantTrialEndsAt), so the column is written through dynamic SQL, only when COL_LENGTH finds it. Dynamic SQL runs outside
-- the ownership chain, with the caller's permissions, and dp_platform may only SELECT platform.Tenant: hence WITH EXECUTE AS OWNER.
-- The dynamic statement is a constant with parameters (nothing is concatenated), and RLS still applies (SESSION_CONTEXT is kept).
-- Privileged: EXECUTE for dp_platform only (the operator console), never listed in security.ProcAccess.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 tenant not found; 50064 not a tenant status; 50075 @Reason NULL or blank;
-- 50076 the tenant is Closed. (The API also refuses a reason over 500 characters before it gets here.)
CREATE OR ALTER PROCEDURE platform.usp_SetTenantStatus
    @Status NVARCHAR(32),
    @Reason NVARCHAR(500),
    @TrialEndsAt DATETIME2(3) = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'platform.usp_SetTenantStatus: no TenantId in SESSION_CONTEXT.', 1;
    IF @Status IS NULL OR @Status NOT IN (N'Trial', N'Active', N'Suspended', N'Closed')
        THROW 50064, N'platform.usp_SetTenantStatus: not a tenant status.', 1;
    SET @Reason = TRIM(@Reason);
    IF @Reason IS NULL OR @Reason = N''
        THROW 50075, N'platform.usp_SetTenantStatus: a reason is required.', 1;
    IF @Status <> N'Trial'
        SET @TrialEndsAt = NULL;

    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Operator NVARCHAR(200) = TRY_CONVERT(NVARCHAR(200), SESSION_CONTEXT(N'OperatorSubject'));
    DECLARE @Ip NVARCHAR(45) = TRY_CONVERT(NVARCHAR(45), SESSION_CONTEXT(N'IpAddress'));
    DECLARE @Before NVARCHAR(32);

    BEGIN TRANSACTION;

    SELECT @Before = Status FROM platform.Tenant WITH (UPDLOCK, HOLDLOCK) WHERE Id = @TenantId;
    IF @Before IS NULL
        THROW 50041, N'platform.usp_SetTenantStatus: tenant not found.', 1;
    IF @Before = N'Closed'
        THROW 50076, N'platform.usp_SetTenantStatus: the tenant is Closed.', 1;

    UPDATE platform.Tenant
    SET Status = @Status, UpdatedAt = @Now, UpdatedBy = @UserId
    WHERE Id = @TenantId;

    IF COL_LENGTH(N'platform.Tenant', N'TrialEndsAt') IS NOT NULL
        EXEC sys.sp_executesql
            N'UPDATE platform.Tenant SET TrialEndsAt = @TrialEndsAt WHERE Id = @TenantId;',
            N'@TenantId UNIQUEIDENTIFIER, @TrialEndsAt DATETIME2(3)',
            @TenantId = @TenantId, @TrialEndsAt = @TrialEndsAt;

    INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @TenantId, N'Tenant', @TenantId, N'Ops:SetTenantStatus',
            (SELECT @Before AS Status FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            (SELECT @Status AS Status, @Reason AS Reason, @TrialEndsAt AS TrialEndsAt, @Operator AS [Operator] FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            @UserId, @Ip, @Now, @Now, @Now, @UserId, @UserId);

    COMMIT TRANSACTION;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_SetTenantStatus TO dp_platform;
