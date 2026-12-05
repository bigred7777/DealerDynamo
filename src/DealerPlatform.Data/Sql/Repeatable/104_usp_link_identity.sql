-- Links (or, with @Subject NULL, unlinks) a user's identity-provider subject; trg_User_IdentityRoute moves the route. Privileged
-- (ruling R14): EXECUTE for dp_platform only, never listed in security.ProcAccess. Acts only inside the tenant in SESSION_CONTEXT
-- (RLS applies too). A subject already routed to another user fails on platform.IdentityRoute's primary key.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 user not found in this tenant.
CREATE OR ALTER PROCEDURE platform.usp_LinkIdentity
    @UserId  UNIQUEIDENTIFIER,
    @Subject NVARCHAR(200)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'platform.usp_LinkIdentity: no TenantId in SESSION_CONTEXT.', 1;

    UPDATE platform.[User]
    SET IdentityProviderSubject = NULLIF(LTRIM(RTRIM(@Subject)), N''),
        UpdatedAt = SYSUTCDATETIME(),
        UpdatedBy = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'))
    WHERE TenantId = @TenantId AND Id = @UserId;
    IF @@ROWCOUNT = 0
        THROW 50041, N'platform.usp_LinkIdentity: user not found in this tenant.', 1;
END
GO
GRANT EXECUTE ON OBJECT::platform.usp_LinkIdentity TO dp_platform;
