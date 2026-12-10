-- Onboards a dealer group (Task 14): the Tenant (Trial), its first Rooftop, a Subscription to the plan, the plan's FeatureFlag
-- rows, the TimeZone TenantSetting, the tenant's roles (usp_ProvisionTenantRoles), the admin User (Invited, no subject) with the
-- GroupAdmin role at the rooftop, an invite (identity.usp_CreateInvite, raw token returned once in @InviteToken) and an
-- 'Ops:CreateTenant' AuditLog row, in one transaction. @AdminUserId returns the admin User's id (optional, so callers written
-- before it existed still work), which the operator console needs to re-send the invite.
-- Privileged: EXECUTE for dp_platform only (the operator console), never listed in security.ProcAccess. Must be called WITHOUT a
-- tenant in SESSION_CONTEXT; it generates the tenant id and pins it in SESSION_CONTEXT read-only (RLS block predicates admit the
-- inserts only for the session's tenant), so the connection is bound to the new tenant afterwards: the caller must dispose it
-- (closing returns it to the pool, and sp_reset_connection clears SESSION_CONTEXT before reuse). Ownership chaining (dbo owns
-- every schema) lets it write tables and call the nested procedures without further grants. The operator's account id and IP, if
-- the caller set them in SESSION_CONTEXT(N'OperatorSubject') / (N'IpAddress'), go into the audit row; the admin's address does not.
-- Module mapping per plan (platform.Plan has no module column): crm → Crm; crm-web → Crm, Websites; dms → Crm, Websites, Dms.
-- Errors: 50060 a tenant is already set in SESSION_CONTEXT; 50061 unknown plan (or a plan with no module mapping); 50062 unknown
-- time zone (not in sys.time_zone_info); 50063 a required value is blank; 50066 the GroupAdmin role template is missing.
-- A duplicate admin address cannot occur (new tenant); errors of the nested procedures propagate unchanged.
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
    SET XACT_ABORT ON;

    SET @TenantId = NULL;
    SET @InviteToken = NULL;
    SET @AdminUserId = NULL;

    IF SESSION_CONTEXT(N'TenantId') IS NOT NULL
        THROW 50060, N'platform.usp_CreateTenant: must be called without a tenant in SESSION_CONTEXT.', 1;

    IF NULLIF(LTRIM(RTRIM(@Name)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@RooftopName)), N'') IS NULL
       OR NULLIF(LTRIM(RTRIM(@DealerCode)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@AdminEmail)), N'') IS NULL
       OR NULLIF(LTRIM(RTRIM(@AdminDisplayName)), N'') IS NULL
        THROW 50063, N'platform.usp_CreateTenant: name, rooftop name, dealer code, admin email and admin display name are required.', 1;

    DECLARE @PlanId UNIQUEIDENTIFIER = (SELECT Id FROM platform.[Plan] WHERE Code = @PlanCode);
    DECLARE @Modules TABLE (Module NVARCHAR(32) NOT NULL PRIMARY KEY);
    INSERT @Modules (Module)
    SELECT m.Module
    FROM (VALUES (N'crm', N'Crm'),
                 (N'crm-web', N'Crm'), (N'crm-web', N'Websites'),
                 (N'dms', N'Crm'), (N'dms', N'Websites'), (N'dms', N'Dms')) m (PlanCode, Module)
    WHERE m.PlanCode = @PlanCode;
    IF @PlanId IS NULL OR NOT EXISTS (SELECT 1 FROM @Modules)
        THROW 50061, N'platform.usp_CreateTenant: unknown plan.', 1;

    IF NOT EXISTS (SELECT 1 FROM sys.time_zone_info WHERE name = @TimeZone)
        THROW 50062, N'platform.usp_CreateTenant: unknown time zone.', 1;

    DECLARE @Id UNIQUEIDENTIFIER = NEWID();
    DECLARE @RooftopId UNIQUEIDENTIFIER = NEWID();
    DECLARE @UserId UNIQUEIDENTIFIER = NEWID();
    DECLARE @Token VARBINARY(32);
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Operator NVARCHAR(200) = TRY_CONVERT(NVARCHAR(200), SESSION_CONTEXT(N'OperatorSubject'));
    DECLARE @Ip NVARCHAR(45) = TRY_CONVERT(NVARCHAR(45), SESSION_CONTEXT(N'IpAddress'));

    -- Binds this session to the new tenant (read-only: nothing later on this connection can switch it).
    EXEC sys.sp_set_session_context @key = N'TenantId', @value = @Id, @read_only = 1;

    BEGIN TRANSACTION;

    INSERT platform.Tenant (Id, Name, Status, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@Id, LTRIM(RTRIM(@Name)), N'Trial', @Now, @Now, NULL, NULL);

    INSERT platform.Rooftop (Id, TenantId, Name, DealerCode, AccountingCompanyId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@RooftopId, @Id, LTRIM(RTRIM(@RooftopName)), LTRIM(RTRIM(@DealerCode)), NULL, @Now, @Now, NULL, NULL);

    INSERT platform.Subscription (Id, TenantId, PlanId, StartsAt, EndsAt, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @Id, @PlanId, @Now, NULL, @Now, @Now, NULL, NULL);

    INSERT platform.FeatureFlag (Id, TenantId, Module, IsEnabled, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @Id, Module, 1, @Now, @Now, NULL, NULL FROM @Modules;

    INSERT platform.TenantSetting (Id, TenantId, [Key], Value, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @Id, N'TimeZone', @TimeZone, @Now, @Now, NULL, NULL);

    EXEC platform.usp_ProvisionTenantRoles;

    INSERT platform.[User] (Id, TenantId, Email, DisplayName, Status, IdentityProviderSubject, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@UserId, @Id, LTRIM(RTRIM(@AdminEmail)), LTRIM(RTRIM(@AdminDisplayName)), N'Invited', NULL, @Now, @Now, NULL, NULL);

    INSERT platform.UserRooftopRole (Id, TenantId, UserId, RooftopId, RoleId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @Id, @UserId, @RooftopId, r.Id, @Now, @Now, NULL, NULL
    FROM platform.Role r
    WHERE r.TenantId = @Id AND r.TemplateCode = N'GroupAdmin';
    IF @@ROWCOUNT <> 1
        THROW 50066, N'platform.usp_CreateTenant: the GroupAdmin role template is missing.', 1;

    EXEC [identity].usp_CreateInvite @UserId = @UserId, @RawToken = @Token OUTPUT;

    INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @Id, N'Tenant', @Id, N'Ops:CreateTenant', NULL,
            (SELECT LTRIM(RTRIM(@Name)) AS Name, @PlanCode AS PlanCode, @RooftopId AS RooftopId, LTRIM(RTRIM(@RooftopName)) AS RooftopName,
                    LTRIM(RTRIM(@DealerCode)) AS DealerCode, @TimeZone AS TimeZone, @UserId AS AdminUserId, @Operator AS [Operator]
             FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            NULL, @Ip, @Now, @Now, @Now, NULL, NULL);

    COMMIT TRANSACTION;

    SET @TenantId = @Id;
    SET @InviteToken = @Token;
    SET @AdminUserId = @UserId;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_CreateTenant TO dp_platform;
