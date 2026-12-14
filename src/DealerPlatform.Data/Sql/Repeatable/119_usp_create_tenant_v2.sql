-- People data encryption (rollout step (a)): successor of platform.usp_CreateTenant (Repeatable/110), which an applied migration executes
-- mid-chain. Onboards a dealer group exactly as usp_CreateTenant does (Tenant (Trial), first Rooftop, Subscription, the plan's FeatureFlag
-- rows, the TimeZone TenantSetting, the tenant's roles, the admin User (Invited, no subject) with GroupAdmin at the rooftop, an invite and
-- an 'Ops:CreateTenant' AuditLog row, in one transaction), with these differences:
-- * The caller supplies both ids (@TenantId, @AdminUserId): it encrypts the admin's address and name under the new dealership's data key,
--   bound to the admin's User id, before calling. A @TenantId that already exists fails on the primary key.
-- * The admin User gets the encrypted values, the key id and the fingerprint. Until Task 7 it also gets the plain @AdminEmail and
--   @AdminDisplayName, which are then required (blank or NULL is 50063); Task 7 ignores them, Task 8 removes them.
-- * The invite comes from identity.usp_CreateInviteV2 (address and fingerprint).
-- Privileged: EXECUTE for dp_platform only (inline below), never listed in security.ProcAccess. Must be called WITHOUT a tenant in
-- SESSION_CONTEXT; it pins @TenantId there read-only, so the caller must dispose the connection afterwards. Ownership chaining lets it
-- write the tables and call the nested procedures. The audit row carries the operator's account id and IP if set in SESSION_CONTEXT,
-- never the admin's address or name.
-- Errors: 50060 a tenant is already set in SESSION_CONTEXT; 50061 unknown plan; 50062 unknown time zone; 50063 a required value is
-- missing or blank (name, rooftop name, dealer code, either id, either ciphertext, the key id, the fingerprint, and in this body the plain
-- address and name); 50066 the GroupAdmin role template is missing. Errors of the nested procedures propagate unchanged.
CREATE OR ALTER PROCEDURE platform.usp_CreateTenantV2
    @TenantId                  UNIQUEIDENTIFIER,
    @AdminUserId               UNIQUEIDENTIFIER,
    @Name                      NVARCHAR(100),
    @PlanCode                  NVARCHAR(40),
    @RooftopName               NVARCHAR(100),
    @DealerCode                NVARCHAR(40),
    @TimeZone                  NVARCHAR(100),
    @AdminEmailEncrypted       VARBINARY(MAX),
    @AdminDisplayNameEncrypted VARBINARY(MAX),
    @AdminEncryptionKeyId      NVARCHAR(100),
    @AdminEmailFingerprint     BINARY(32),
    @InviteToken               VARBINARY(32) OUTPUT,
    @AdminEmail                NVARCHAR(320) = NULL,
    @AdminDisplayName          NVARCHAR(100) = NULL
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    SET @InviteToken = NULL;

    IF SESSION_CONTEXT(N'TenantId') IS NOT NULL
        THROW 50060, N'platform.usp_CreateTenantV2: must be called without a tenant in SESSION_CONTEXT.', 1;

    IF @TenantId IS NULL OR @AdminUserId IS NULL
       OR NULLIF(LTRIM(RTRIM(@Name)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@RooftopName)), N'') IS NULL
       OR NULLIF(LTRIM(RTRIM(@DealerCode)), N'') IS NULL
       OR @AdminEmailEncrypted IS NULL OR DATALENGTH(@AdminEmailEncrypted) = 0
       OR @AdminDisplayNameEncrypted IS NULL OR DATALENGTH(@AdminDisplayNameEncrypted) = 0
       OR NULLIF(LTRIM(RTRIM(@AdminEncryptionKeyId)), N'') IS NULL OR @AdminEmailFingerprint IS NULL
       OR NULLIF(LTRIM(RTRIM(@AdminEmail)), N'') IS NULL OR NULLIF(LTRIM(RTRIM(@AdminDisplayName)), N'') IS NULL
        THROW 50063, N'platform.usp_CreateTenantV2: name, rooftop name, dealer code, both ids, the encrypted admin values, key id, fingerprint, admin email and admin display name are required.', 1;

    DECLARE @PlanId UNIQUEIDENTIFIER = (SELECT Id FROM platform.[Plan] WHERE Code = @PlanCode);
    DECLARE @Modules TABLE (Module NVARCHAR(32) NOT NULL PRIMARY KEY);
    INSERT @Modules (Module)
    SELECT m.Module
    FROM (VALUES (N'crm', N'Crm'),
                 (N'crm-web', N'Crm'), (N'crm-web', N'Websites'),
                 (N'dms', N'Crm'), (N'dms', N'Websites'), (N'dms', N'Dms')) m (PlanCode, Module)
    WHERE m.PlanCode = @PlanCode;
    IF @PlanId IS NULL OR NOT EXISTS (SELECT 1 FROM @Modules)
        THROW 50061, N'platform.usp_CreateTenantV2: unknown plan.', 1;

    IF NOT EXISTS (SELECT 1 FROM sys.time_zone_info WHERE name = @TimeZone)
        THROW 50062, N'platform.usp_CreateTenantV2: unknown time zone.', 1;

    DECLARE @Id UNIQUEIDENTIFIER = @TenantId;
    DECLARE @RooftopId UNIQUEIDENTIFIER = NEWID();
    DECLARE @UserId UNIQUEIDENTIFIER = @AdminUserId;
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

    INSERT platform.[User] (Id, TenantId, Email, DisplayName, EmailEncrypted, DisplayNameEncrypted, EncryptionKeyId, EmailFingerprint, Status,
                            IdentityProviderSubject, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@UserId, @Id, LTRIM(RTRIM(@AdminEmail)), LTRIM(RTRIM(@AdminDisplayName)), @AdminEmailEncrypted, @AdminDisplayNameEncrypted,
            @AdminEncryptionKeyId, @AdminEmailFingerprint, N'Invited', NULL, @Now, @Now, NULL, NULL);

    INSERT platform.UserRooftopRole (Id, TenantId, UserId, RooftopId, RoleId, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    SELECT NEWID(), @Id, @UserId, @RooftopId, r.Id, @Now, @Now, NULL, NULL
    FROM platform.Role r
    WHERE r.TenantId = @Id AND r.TemplateCode = N'GroupAdmin';
    IF @@ROWCOUNT <> 1
        THROW 50066, N'platform.usp_CreateTenantV2: the GroupAdmin role template is missing.', 1;

    EXEC [identity].usp_CreateInviteV2 @UserId = @UserId, @RawToken = @Token OUTPUT;

    INSERT platform.AuditLog (Id, TenantId, EntityType, EntityId, Action, BeforeJson, AfterJson, UserId, IpAddress, At, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (NEWID(), @Id, N'Tenant', @Id, N'Ops:CreateTenant', NULL,
            (SELECT LTRIM(RTRIM(@Name)) AS Name, @PlanCode AS PlanCode, @RooftopId AS RooftopId, LTRIM(RTRIM(@RooftopName)) AS RooftopName,
                    LTRIM(RTRIM(@DealerCode)) AS DealerCode, @TimeZone AS TimeZone, @UserId AS AdminUserId, @Operator AS [Operator]
             FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
            NULL, @Ip, @Now, @Now, @Now, NULL, NULL);

    COMMIT TRANSACTION;

    SET @InviteToken = @Token;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_CreateTenantV2 TO dp_platform;
