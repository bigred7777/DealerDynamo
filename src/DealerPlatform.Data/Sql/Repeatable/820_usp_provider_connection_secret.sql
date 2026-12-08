-- Provider connection secrets (Plan 4 Task 5, spec 7.3). integration.ProviderConnectionSecret is ProcOnly: dp_app is denied every direct
-- access and reaches it only through these two procedures (EXECUTE from security.ProcAccess). Both act only inside the tenant in
-- SESSION_CONTEXT, with an explicit TenantId predicate on top of RLS. The ciphertext is produced by the application (IFieldEncryptor, purpose
-- integration.ProviderConnectionSecret.Credentials) bound to @SecretId, which the application generates before encrypting.
-- dp_platform (the ops endpoints) may put a secret but never read one back: the migration DENYs it EXECUTE on usp_GetProviderConnectionSecret,
-- overriding what it inherits as a member of dp_app.
-- Errors: 50040 no tenant in SESSION_CONTEXT; 50041 connection not found in this tenant.
CREATE OR ALTER PROCEDURE integration.usp_PutProviderConnectionSecret
    @SecretId        UNIQUEIDENTIFIER,
    @ConnectionId    UNIQUEIDENTIFIER,
    @Ciphertext      VARBINARY(MAX),
    @EncryptionKeyId NVARCHAR(100)
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    DECLARE @UserId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'UserId'));
    DECLARE @Now DATETIME2(3) = SYSUTCDATETIME();
    DECLARE @Version INT;
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_PutProviderConnectionSecret: no TenantId in SESSION_CONTEXT.', 1;

    -- Joins the caller's transaction if there is one. The connection row's update lock serialises concurrent rotations of one connection,
    -- so versions never collide. Any error rolls back (XACT_ABORT).
    BEGIN TRANSACTION;
    IF NOT EXISTS (SELECT 1 FROM integration.ProviderConnection WITH (UPDLOCK, HOLDLOCK) WHERE TenantId = @TenantId AND Id = @ConnectionId)
        THROW 50041, N'integration.usp_PutProviderConnectionSecret: connection not found in this tenant.', 1;

    SELECT @Version = ISNULL(MAX(Version), 0) + 1
    FROM integration.ProviderConnectionSecret
    WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId;

    UPDATE integration.ProviderConnectionSecret
    SET RetiredAt = @Now, UpdatedAt = @Now, UpdatedBy = @UserId
    WHERE TenantId = @TenantId AND ConnectionId = @ConnectionId AND RetiredAt IS NULL;

    INSERT integration.ProviderConnectionSecret (Id, TenantId, ConnectionId, Version, Ciphertext, EncryptionKeyId, RetiredAt, CreatedAt, UpdatedAt, CreatedBy, UpdatedBy)
    VALUES (@SecretId, @TenantId, @ConnectionId, @Version, @Ciphertext, @EncryptionKeyId, NULL, @Now, @Now, @UserId, @UserId);
    COMMIT TRANSACTION;

    SELECT @SecretId AS SecretId, @Version AS Version;
END
GO
GRANT EXECUTE ON OBJECT::integration.usp_PutProviderConnectionSecret TO dp_platform;
GO
-- Every secret version a reader may use: the current one (RetiredAt NULL) and any retired less than 24 hours ago (still accepted for webhook
-- signature verification after a rotation), current first, then newest first. Nothing outside the tenant in SESSION_CONTEXT.
CREATE OR ALTER PROCEDURE integration.usp_GetProviderConnectionSecret
    @ConnectionId UNIQUEIDENTIFIER
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @TenantId UNIQUEIDENTIFIER = TRY_CONVERT(UNIQUEIDENTIFIER, SESSION_CONTEXT(N'TenantId'));
    IF @TenantId IS NULL
        THROW 50040, N'integration.usp_GetProviderConnectionSecret: no TenantId in SESSION_CONTEXT.', 1;

    SELECT Id, Version, Ciphertext, EncryptionKeyId, CreatedAt, RetiredAt
    FROM integration.ProviderConnectionSecret
    WHERE TenantId = @TenantId
      AND ConnectionId = @ConnectionId
      AND (RetiredAt IS NULL OR RetiredAt > DATEADD(HOUR, -24, SYSUTCDATETIME()))
    ORDER BY CASE WHEN RetiredAt IS NULL THEN 0 ELSE 1 END, Version DESC;
END
