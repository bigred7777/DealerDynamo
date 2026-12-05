-- Retires a tenant's data key (sets RetiredAt) so a new one can become active. dp_app has no UPDATE on platform.TenantDataKey
-- (manifest: ReadInsert); it reaches the table only through this procedure, listed in security.ProcAccess. Acts only inside the
-- tenant in SESSION_CONTEXT (RLS applies too). Retired keys are kept: older ciphertext still decrypts by KeyId.
-- Errors: 50050 no tenant in SESSION_CONTEXT; 50051 no active key with that KeyId in this tenant (unknown or already retired).
CREATE OR ALTER PROCEDURE platform.usp_RetireDataKey
    @KeyId NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50050, N'platform.usp_RetireDataKey: no TenantId in SESSION_CONTEXT.', 1;

    UPDATE platform.TenantDataKey
    SET RetiredAt = SYSUTCDATETIME(),
        UpdatedAt = SYSUTCDATETIME(),
        UpdatedBy = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'))
    WHERE TenantId = @TenantId AND KeyId = @KeyId AND RetiredAt IS NULL;
    IF @@ROWCOUNT = 0
        THROW 50051, N'platform.usp_RetireDataKey: no active data key with that id in this tenant.', 1;
END
